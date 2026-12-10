import * as crypto from "crypto";
import * as fs from "fs";
import * as path from "path";
import { ResolvedSettings, isFile } from "./settings";

export interface CommandLine {
  command: string;
  args: string[];
  env: Record<string, string>;
  /** How the gateway was found, for the output channel. */
  description: string;
}

export const KEY_ENV = "Gateway__ManagementKey";
export const COMPOSE_KEY_ENV = "APIM_LOCAL_MANAGEMENT_KEY";
export const CONTAINER_PORT = 8080;

/** A random management key for a gateway the extension starts. */
export function newManagementKey(): string {
  return crypto.randomBytes(24).toString("base64url");
}

/** The gateway's own options: paths and port as arguments, and the key in the environment, not the command line. */
export function gatewayArgs(s: ResolvedSettings, port: number): string[] {
  const args = ["--artifacts", s.artifactsPath];
  if (s.localSettingsPath) args.push("--settings", s.localSettingsPath);
  if (s.overridesPath) args.push("--overrides", s.overridesPath);
  args.push("--generated", s.generatedPath, "--port", String(port));
  return args;
}

export function gatewayEnv(s: ResolvedSettings, key: string): Record<string, string> {
  return { ...s.env, [KEY_ENV]: key, Gateway__DebugExpressions: String(s.debugExpressions), Gateway__ExpressionSourceMapping: s.expressionSourceMapping ?? "policy" };
}

export interface ToolLookup {
  /** The path to the global `apim-local` command, if it's on PATH. */
  globalTool?: string;
  /** True when a local tool manifest in the workspace lists apim-local. */
  localTool: boolean;
}

/** Looks for the apim-local .NET tool: on PATH, then in the workspace's tool manifest. */
export function findTool(workspaceFolder: string, envPath = process.env.PATH ?? "", platform = process.platform): ToolLookup {
  const names = platform === "win32" ? ["apim-local.exe", "apim-local.cmd", "apim-local"] : ["apim-local"];
  let globalTool: string | undefined;
  for (const dir of envPath.split(path.delimiter).filter(Boolean)) {
    const hit = names.map(n => path.join(dir, n)).find(isFile);
    if (hit) { globalTool = hit; break; }
  }
  let localTool = false;
  const manifest = path.join(workspaceFolder, ".config", "dotnet-tools.json");
  try {
    const tools = JSON.parse(fs.readFileSync(manifest, "utf8"))?.tools ?? {};
    localTool = Object.keys(tools).some(k => k.toLowerCase() === "apim-local");
  } catch { /* No manifest. */ }
  return { globalTool, localTool };
}

export class GatewayNotFoundError extends Error {}

/**
 * The local-mode command line, from `apimLocal.local.gateway`: `tool` for the .NET tool (global on PATH,
 * then the workspace's local tool), a `.dll` run with dotnet, or a `.csproj` run with `dotnet run`.
 */
export function localCommand(s: ResolvedSettings, port: number, key: string, tools?: ToolLookup): CommandLine {
  const args = gatewayArgs(s, port);
  const env = gatewayEnv(s, key);
  const gateway = s.local.gateway;
  const dotnet = s.local.dotnetPath || "dotnet";

  if (gateway.toLowerCase() === "tool") {
    const t = tools ?? findTool(s.workspaceFolder);
    if (t.globalTool) return { command: t.globalTool, args, env, description: `the apim-local .NET tool (${t.globalTool})` };
    if (t.localTool) return { command: dotnet, args: ["tool", "run", "apim-local", "--", ...args], env, description: "the workspace's apim-local local tool" };
    throw new GatewayNotFoundError(
      "The apim-local .NET tool isn't installed. Install it with \"dotnet tool install --global apim-local\", or set apimLocal.local.gateway to the path of ApimLocal.Gateway.dll or its .csproj file.");
  }

  const target = path.resolve(s.workspaceFolder, gateway);
  if (!isFile(target)) throw new GatewayNotFoundError(`apimLocal.local.gateway points at ${target}, which doesn't exist.`);
  if (/\.dll$/i.test(target)) return { command: dotnet, args: [target, ...args], env, description: target };
  if (/\.csproj$/i.test(target)) {
    return { command: dotnet, args: ["run", "--project", target, "--", ...args], env, description: `${target} (dotnet run)` };
  }
  throw new GatewayNotFoundError(`apimLocal.local.gateway must be "tool", a .dll file, or a .csproj file, not ${target}.`);
}

/** A container name that's stable per workspace, so a leftover container is found and replaced. */
export function containerName(workspaceFolder: string): string {
  const hash = crypto.createHash("sha256").update(workspaceFolder).digest("hex").slice(0, 8);
  return `apim-local-${hash}`;
}

/** Where the container sees the workspace's files. */
export interface ContainerPaths {
  artifacts: string;
  generated: string;
  localSettings: string;
  overrides: string;
}

/**
 * On macOS and Linux, the container sees each file at its own absolute path, so the gateway reports
 * and compiles your real paths: the debugger matches breakpoints exactly, with no source map. Windows
 * paths can't exist in a Linux container, so there the files go under /config and /settings.
 */
export function containerPaths(s: ResolvedSettings, platform = process.platform): ContainerPaths {
  if (platform === "win32") {
    return { artifacts: "/config", generated: "/apim-local/generated", localSettings: "/settings/apim-local.yaml", overrides: "/settings/overrides.yaml" };
  }
  return { artifacts: s.artifactsPath, generated: s.generatedPath, localSettings: s.localSettingsPath, overrides: s.overridesPath };
}

/** A read-only or read-write bind mount, with --mount so paths with colons work. */
function mount(source: string, target: string, readonly: boolean): string[] {
  return ["--mount", `type=bind,source=${source},target=${target}${readonly ? ",readonly" : ""}`];
}

/**
 * The `docker run` arguments: artifacts read-only at /config, local settings and overrides read-only
 * under /settings, the generated folder read-write so sources land in the workspace, the port on
 * 127.0.0.1 only (port 0 lets Docker choose), and host.docker.internal mapped to the host. On Linux it
 * runs as your user; pass user "" to run as the image's own user.
 */
export function dockerRunArgs(s: ResolvedSettings, port: number, key: string, user = hostUser(), platform = process.platform): string[] {
  const env = dockerRunEnv(s, key, platform);
  const paths = containerPaths(s, platform);
  const args = [
    "run", "--detach", "--rm",
    "--name", containerName(s.workspaceFolder),
    "--publish", port === 0 ? `127.0.0.1::${CONTAINER_PORT}` : `127.0.0.1:${port}:${CONTAINER_PORT}`,
    "--add-host", "host.docker.internal:host-gateway",
    // On Linux, run as your user, so generated sources in the workspace aren't owned by root.
    ...(user ? ["--user", user] : []),
    ...mount(s.artifactsPath, paths.artifacts, true),
    ...mount(s.generatedPath, paths.generated, false),
  ];
  if (s.localSettingsPath) args.push(...mount(s.localSettingsPath, paths.localSettings, true));
  if (s.overridesPath) args.push(...mount(s.overridesPath, paths.overrides, true));
  // Pass values through the environment of the docker process (-e NAME), so the key isn't in the command line.
  for (const name of Object.keys(env).sort()) args.push("--env", name);
  args.push(s.docker.image);
  return args;
}

/** `uid:gid` on Linux, where bind-mounted files keep the container user's ownership; undefined elsewhere. */
export function hostUser(platform = process.platform): string | undefined {
  if (platform !== "linux" || typeof process.getuid !== "function" || typeof process.getgid !== "function") return undefined;
  return `${process.getuid()}:${process.getgid()}`;
}

/** The environment for the docker process that `dockerRunArgs` reads with `--env NAME`. */
export function dockerRunEnv(s: ResolvedSettings, key: string, platform = process.platform): Record<string, string> {
  const paths = containerPaths(s, platform);
  const env: Record<string, string> = {
    ...s.env,
    [KEY_ENV]: key,
    Gateway__DebugExpressions: String(s.debugExpressions),
    Gateway__ExpressionSourceMapping: s.expressionSourceMapping ?? "policy",
    Gateway__ConfigPath: paths.artifacts,
    Gateway__GeneratedPath: paths.generated,
  };
  if (s.localSettingsPath) env.Gateway__LocalSettingsPath = paths.localSettings;
  if (s.overridesPath) env.Gateway__OverridesPath = paths.overrides;
  return env;
}

/** `docker compose` arguments for a compose file and one of its services. */
export function composeArgs(s: ResolvedSettings, ...rest: string[]): string[] {
  return ["compose", "--file", path.resolve(s.workspaceFolder, s.docker.composeFile), ...rest];
}

/** Parses `docker port` output, such as `127.0.0.1:49153` or `0.0.0.0:8080` and `[::]:8080`, to a port number. */
export function parseDockerPort(output: string): number | undefined {
  for (const line of output.split(/\r?\n/)) {
    const m = /:(\d+)\s*$/.exec(line.trim());
    if (m) return Number(m[1]);
  }
  return undefined;
}
