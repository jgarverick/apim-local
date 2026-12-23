import * as fs from "fs";
import * as path from "path";
import * as vscode from "vscode";
import { GatewayController } from "../controller";
import {
  CoreclrAttach, SESSION_NAME, VSDBG_FALLBACK_BASE, VSDBG_PATH, dockerAttachConfig, isMicrosoftVsCode, localAttachConfig,
  vsdbgBaseFromScript, vsdbgRuntimeId, vsdbgUrl,
} from "../core/debugConfig";
import { exec } from "../runners/process";

export const CSHARP_EXTENSION = "ms-dotnettools.csharp";

/** How long to wait for the C# extension to finish starting before trying to attach anyway. */
const CSHARP_READY_TIMEOUT_MS = 60_000;

export type DebugResult = "attached" | "missing-csharp" | "not-running" | "unsupported" | "failed";

/**
 * Debugs policy expressions: starts the gateway if it isn't running, then attaches the C# extension's
 * debugger to it, locally or in its container. Attaching right after the gateway starts binds
 * breakpoints before the first request, and works the same for the .NET tool, a DLL, or a project.
 */
export class GatewayDebugger implements vscode.Disposable {
  private session?: vscode.DebugSession;
  private readonly subscriptions: vscode.Disposable[] = [];

  constructor(private readonly controller: GatewayController, private readonly storage: vscode.Uri) {
    this.subscriptions.push(
      vscode.debug.onDidStartDebugSession(s => { if (s.configuration.apimLocal) this.session = s; }),
      vscode.debug.onDidTerminateDebugSession(s => { if (s === this.session) this.session = undefined; }),
    );
    // Detach before the gateway stops, so the debugger doesn't report the process vanishing.
    controller.beforeStop = () => this.detach();
  }

  get activeSession(): vscode.DebugSession | undefined {
    return this.session;
  }

  async debug(): Promise<DebugResult> {
    const csharp = vscode.extensions.getExtension(CSHARP_EXTENSION);
    if (!csharp) {
      // Don't wait on the prompt: everything else keeps working without the C# extension.
      void vscode.window.showInformationMessage(
        "Debugging policy expressions uses the C# extension's .NET debugger. Install the C# extension?", "Install").then(choice => {
        if (choice === "Install") void vscode.commands.executeCommand("workbench.extensions.installExtension", CSHARP_EXTENSION);
      });
      return "missing-csharp";
    }
    if (this.session) {
      await vscode.commands.executeCommand("workbench.debug.action.focusRepl");
      return "attached";
    }
    // The coreclr debugger is registered when the C# extension activates.
    try {
      this.controller.log("Starting the C# extension…");
      const api = await csharp.activate() as { initializationFinished?: () => Promise<void> } | undefined;
      // activate() returns before the C# extension registers its debugger, and a coreclr session
      // started in that gap fails with a modal error. initializationFinished() covers the registration.
      await Promise.race([api?.initializationFinished?.(), new Promise(r => setTimeout(r, CSHARP_READY_TIMEOUT_MS))]);
    } catch (err) {
      void vscode.window.showErrorMessage(`The C# extension didn't start, so its debugger isn't available: ${err instanceof Error ? err.message : String(err)}`);
      return "failed";
    }
    if (this.controller.current.status !== "running") {
      // A gateway Aspire is already running on these artifacts is the one to debug, not a second one.
      await this.controller.aspireGateways.ready();
      await this.controller.aspireGateways.refresh();
      const aspire = this.controller.ownAspireGateways();
      if (aspire.length) {
        const gateway = await this.controller.aspireGateways.pick(aspire);
        if (!gateway) return "not-running";
        await this.controller.attachAspire(gateway);
      }
      else await this.controller.start();
      if (!this.controller.gateway) return "not-running";
    }
    const s = this.controller.current;
    const connection = this.controller.connection;
    const pid = s.info?.processId;
    if (!pid) {
      void vscode.window.showErrorMessage("The gateway didn't report its process ID, so the debugger can't attach to it.");
      return "failed";
    }

    let config: CoreclrAttach;
    if (s.info?.inContainer) {
      if (!connection?.containerId) {
        void vscode.window.showWarningMessage("Debugging a gateway in a container works for containers that the extension or Aspire started. Start the gateway in Docker mode, or select Attach to Aspire.");
        return "unsupported";
      }
      if (!isMicrosoftVsCode(vscode.env.appName)) {
        void vscode.window.showWarningMessage(`Debugging in a container uses Microsoft's vsdbg debugger, whose license allows it only with Microsoft's builds of Visual Studio Code, not ${vscode.env.appName}. Run the gateway in local mode to debug it here.`);
        return "unsupported";
      }
      // For an Aspire gateway, the container's ID comes from a file in the workspace.
      if (s.aspire && !vscode.workspace.isTrusted) {
        void vscode.window.showWarningMessage("Debugging puts a debugger in the container that this workspace names, so it needs a trusted workspace.");
        return "unsupported";
      }
      const ready = await this.prepareContainer(connection.containerId);
      if (!ready) return "failed";
      config = dockerAttachConfig({
        containerId: connection.containerId, processId: pid,
        workspaceFolder: this.controller.workspaceFolder()?.uri.fsPath ?? process.cwd(),
        pathMap: {
          [s.info?.paths?.artifacts ?? ""]: this.controller.artifactsRoot ?? "",
          [s.info?.paths?.generated ?? ""]: this.controller.generatedRoot ?? "",
        },
      });
    } else {
      config = localAttachConfig(pid);
    }

    this.controller.log(`Attaching the debugger to process ${pid}${s.info?.inContainer ? " in the container" : ""}…`);
    const ok = await vscode.debug.startDebugging(this.controller.workspaceFolder(), config as unknown as vscode.DebugConfiguration);
    if (!ok) {
      void vscode.window.showErrorMessage("Couldn't attach the debugger to the gateway. See the Debug Console for details.");
      return "failed";
    }
    this.controller.log(`Debugger attached to process ${pid}${s.info?.inContainer ? " in the container" : ""}.`);
    return "attached";
  }

  async detach(): Promise<void> {
    if (this.session) await vscode.debug.stopDebugging(this.session);
    this.session = undefined;
  }

  /** Puts vsdbg in the container at /vsdbg if it isn't there: downloaded once per runtime, then copied in. */
  private async prepareContainer(containerId: string): Promise<boolean> {
    const has = await exec("docker", ["exec", containerId, "sh", "-c", `test -x ${VSDBG_PATH}`]).catch(() => undefined);
    if (has?.code === 0) return true;

    const uname = await exec("docker", ["exec", containerId, "uname", "-m"]).catch(() => undefined);
    const musl = await exec("docker", ["exec", containerId, "sh", "-c", "ls /lib/ld-musl-* >/dev/null 2>&1"]).catch(() => undefined);
    const rid = uname?.code === 0 ? vsdbgRuntimeId(uname.stdout, musl?.code === 0) : undefined;
    if (!rid) {
      void vscode.window.showErrorMessage(`vsdbg doesn't support this container's architecture (${uname?.stdout.trim() || "unknown"}).`);
      return false;
    }
    let folder: string;
    try {
      folder = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: `Downloading the .NET debugger (vsdbg) for ${rid}` },
        () => this.download(rid));
    } catch (err) {
      void vscode.window.showErrorMessage(`Couldn't download vsdbg: ${err instanceof Error ? err.message : String(err)}`);
      return false;
    }
    const copy = await exec("docker", ["cp", folder, `${containerId}:/vsdbg`]).catch(err => ({ code: 1, stdout: "", stderr: String(err) }));
    if (copy.code !== 0) {
      void vscode.window.showErrorMessage(`Couldn't copy vsdbg into the container: ${copy.stderr.trim()}`);
      return false;
    }
    // As root, whatever user the gateway runs as: make vsdbg executable, and the folder writable only by root.
    const perms = await exec("docker", ["exec", "--user", "0", containerId, "sh", "-c", `chmod -R a+rX,go-w /vsdbg && chmod 755 ${VSDBG_PATH}`]).catch(() => undefined);
    if (perms?.code !== 0) {
      void vscode.window.showErrorMessage(`Couldn't make vsdbg executable in the container: ${perms?.stderr.trim() ?? ""}`);
      return false;
    }
    this.controller.log(`Copied vsdbg (${rid}) into the container at /vsdbg.`);
    return true;
  }

  /** Downloads and unpacks vsdbg from Microsoft into the extension's global storage, once per runtime. */
  async download(rid: string): Promise<string> {
    const folder = path.join(this.storage.fsPath, "vsdbg", rid);
    if (fs.existsSync(path.join(folder, "vsdbg"))) return folder;

    // Read the current download location from Microsoft's own script; fall back to a known one.
    let base = VSDBG_FALLBACK_BASE;
    try {
      const script = await (await fetch("https://aka.ms/getvsdbgsh", { signal: AbortSignal.timeout(15000) })).text();
      base = vsdbgBaseFromScript(script) ?? base;
    } catch { /* Use the fallback. */ }
    const url = vsdbgUrl(base, rid);
    this.controller.log(`Downloading vsdbg from ${url}`);

    const res = await fetch(url, { signal: AbortSignal.timeout(300000) });
    if (!res.ok) throw new Error(`${url} returned ${res.status}.`);
    const staging = `${folder}.partial`;
    fs.rmSync(staging, { recursive: true, force: true });
    fs.mkdirSync(staging, { recursive: true });
    const archive = path.join(staging, "vsdbg.tar.gz");
    fs.writeFileSync(archive, Buffer.from(await res.arrayBuffer()));
    // tar ships with Windows 10 and later, macOS, and Linux.
    const untar = await exec("tar", ["-xzf", archive, "-C", staging]);
    if (untar.code !== 0) throw new Error(`Couldn't unpack vsdbg: ${untar.stderr.trim()}`);
    fs.rmSync(archive);
    // The archive has no execute bit on vsdbg and world-writable folders. Like Microsoft's getvsdbg.sh,
    // make vsdbg executable, and don't let other users change the debugger before it's copied anywhere.
    restrictPermissions(staging);
    fs.chmodSync(path.join(staging, "vsdbg"), 0o755);
    fs.rmSync(folder, { recursive: true, force: true });
    fs.renameSync(staging, folder);
    return folder;
  }

  dispose(): void {
    this.subscriptions.forEach(d => d.dispose());
  }
}

/** Folders 755 and files 644, recursively. Windows ignores these modes. */
export function restrictPermissions(dir: string): void {
  fs.chmodSync(dir, 0o755);
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const p = path.join(dir, entry.name);
    if (entry.isDirectory()) restrictPermissions(p);
    else if (entry.isFile()) fs.chmodSync(p, 0o644);
  }
}

export { SESSION_NAME };
