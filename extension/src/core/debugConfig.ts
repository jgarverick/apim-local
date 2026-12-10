/**
 * Debug configurations for the C# extension's `coreclr` debugger. The extension doesn't include a
 * debugger: it attaches the C# extension's one to the gateway process, locally or in a container.
 */
export interface CoreclrAttach {
  type: "coreclr";
  request: "attach";
  name: string;
  processId: number | string;
  justMyCode: boolean;
  /** Marks sessions the extension started, so it can end them when the gateway stops. */
  apimLocal: true;
  pipeTransport?: {
    pipeCwd: string;
    pipeProgram: string;
    pipeArgs: string[];
    debuggerPath: string;
    quoteArgs: boolean;
  };
  sourceFileMap?: Record<string, string>;
}

export const SESSION_NAME = "APIM Local: gateway";

/**
 * Attaches to a gateway process on this machine. Just My Code stays on: the gateway is a release build,
 * while generated expressions compile with debug information, so the debugger stops only in your policies.
 */
export function localAttachConfig(processId: number): CoreclrAttach {
  return { type: "coreclr", request: "attach", name: SESSION_NAME, processId, justMyCode: true, apimLocal: true };
}

/**
 * Attaches to a gateway in a container: the debugger runs inside it (at /vsdbg) through `docker exec`,
 * and the source file map points the container's paths at the workspace, so breakpoints set in
 * workspace files bind in the container.
 */
export function dockerAttachConfig(opts: {
  containerId: string;
  processId: number;
  workspaceFolder: string;
  /** Container path to workspace path, for the folders the container sees elsewhere (on Windows). */
  pathMap?: Record<string, string>;
  docker?: string;
}): CoreclrAttach {
  // Only paths that differ need a map; on macOS and Linux the container sees the workspace's own paths.
  const sourceFileMap = Object.fromEntries(Object.entries(opts.pathMap ?? {}).filter(([from, to]) => from && to && from !== to));
  return {
    type: "coreclr", request: "attach", name: SESSION_NAME, processId: opts.processId, justMyCode: true, apimLocal: true,
    pipeTransport: {
      pipeCwd: opts.workspaceFolder,
      pipeProgram: opts.docker ?? "docker",
      pipeArgs: ["exec", "-i", opts.containerId],
      debuggerPath: VSDBG_PATH,
      quoteArgs: false,
    },
    ...(Object.keys(sourceFileMap).length ? { sourceFileMap } : {}),
  };
}

/** Where the extension puts vsdbg in a container. */
export const VSDBG_PATH = "/vsdbg/vsdbg";

/**
 * The vsdbg runtime ID for a container, from `uname -m` and whether its C library is musl (Alpine).
 * Returns undefined for an architecture vsdbg doesn't support.
 */
export function vsdbgRuntimeId(unameMachine: string, musl: boolean): string | undefined {
  const arch = ({ x86_64: "x64", amd64: "x64", aarch64: "arm64", arm64: "arm64", armv7l: "arm" } as Record<string, string>)[unameMachine.trim()];
  if (!arch) return undefined;
  if (musl) return arch === "arm" ? undefined : `linux-musl-${arch}`;
  return `linux-${arch}`;
}

/**
 * Microsoft's download base for the latest vsdbg, as in https://aka.ms/getvsdbgsh. The extension reads
 * the current value from that script when it can, and falls back to this one.
 */
export const VSDBG_FALLBACK_BASE = "https://download.visualstudio.microsoft.com/download/pr/d93f66b9-311f-4c85-8812-48e1350348ff";

/** Reads the default download base from Microsoft's getvsdbg.sh script. */
export function vsdbgBaseFromScript(script: string): string | undefined {
  return /^__MetaBaseUrl=["']?(https:\/\/download\.visualstudio\.microsoft\.com\/[^"'\s]+)["']?\s*$/m.exec(script)?.[1];
}

export function vsdbgUrl(base: string, runtimeId: string): string {
  return `${base.replace(/\/+$/, "")}/vsdbg-${runtimeId}.tar.gz`;
}

/** True for Microsoft's own builds of VS Code, the only ones vsdbg's license allows it to run with. */
export function isMicrosoftVsCode(appName: string): boolean {
  return /^Visual Studio Code( - Insiders| - Exploration)?$/.test(appName.trim());
}
