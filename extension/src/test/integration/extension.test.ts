import * as assert from "assert";
import { ChildProcess, execFileSync, spawn } from "child_process";
import * as fs from "fs";
import * as path from "path";
import * as vscode from "vscode";
import { GatewayClient } from "../../core/client";
import { containerName } from "../../core/commands";
import { parseReadyLine } from "../../core/ready";
import type { ApimLocalApi } from "../../extension";
import { writeAspireFile } from "../aspireFile";
import type { GatewayState, Status } from "../../controller";
import { isRunning } from "../../runners/process";

/**
 * Runs in VS Code against test-fixtures/workspace, whose settings point at the repository's sample
 * artifacts and at the gateway DLL in APIM_LOCAL_GATEWAY. CI builds the gateway first.
 */
suite("APIM Local", function () {
  this.timeout(120000);
  let api: ApimLocalApi;

  suiteSetup(async () => {
    assert.ok(process.env.APIM_LOCAL_GATEWAY, "Set APIM_LOCAL_GATEWAY to the built ApimLocal.Gateway.dll.");
    const ext = vscode.extensions.getExtension<ApimLocalApi>("jgarverick.apim-local");
    assert.ok(ext, "The extension is installed in the test instance.");
    api = await ext.activate();
  });

  suiteTeardown(async () => {
    await api?.controller.stop();
  });

  function waitForStatus(status: Status, timeoutMs = 90000): Promise<GatewayState> {
    const c = api.controller;
    if (c.current.status === status) return Promise.resolve(c.current);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { sub.dispose(); reject(new Error(`Timed out waiting for ${status}; the gateway is ${c.current.status}: ${c.current.message ?? ""}`)); }, timeoutMs);
      const sub = c.onDidChangeState(s => {
        if (s.status === status) { clearTimeout(timer); sub.dispose(); resolve(s); }
      });
    });
  }

  test("activates and starts stopped", () => {
    assert.strictEqual(api.controller.current.status, "stopped");
  });

  test("starts the gateway on a free port and connects", async () => {
    const running = waitForStatus("running");
    await vscode.commands.executeCommand("apimLocal.start");
    const s = await running;
    assert.ok(s.port && s.port !== 0, `port ${s.port}`);
    assert.strictEqual(s.mode, "local");
    assert.strictEqual(s.errorCount, 0);
    assert.strictEqual(s.info?.apiVersion, 1);
    const client = api.controller.gateway!;
    assert.ok(client.key, "the extension set a management key");
    await assert.rejects(new GatewayClient(client.baseUrl).info(), /management key/);
  });

  test("the event stream connects", async () => {
    const deadline = Date.now() + 10000;
    while (!api.controller.current.live && Date.now() < deadline) await new Promise(r => setTimeout(r, 100));
    assert.ok(api.controller.current.live);
  });

  test("reloads the configuration", async () => {
    await vscode.commands.executeCommand("apimLocal.reload");
    assert.strictEqual(api.controller.current.status, "running");
  });

  test("opens the control surface in a panel", async () => {
    await vscode.commands.executeCommand("apimLocal.openControlSurface");
    const tabs = vscode.window.tabGroups.all.flatMap(g => g.tabs);
    const tab = tabs.find(t => t.input instanceof vscode.TabInputWebview && t.label === "APIM Local");
    assert.ok(tab, `tabs: ${tabs.map(t => t.label).join(", ")}`);
    await vscode.commands.executeCommand("workbench.action.closeAllEditors");
  });

  test("stops the gateway and leaves no process behind", async () => {
    const pid = api.controller.current.info!.processId;
    assert.ok(isRunning(pid));
    await vscode.commands.executeCommand("apimLocal.stop");
    assert.strictEqual(api.controller.current.status, "stopped");
    assert.ok(!isRunning(pid), `process ${pid} is still running`);
  });

  test("restarts", async () => {
    await vscode.commands.executeCommand("apimLocal.start");
    const first = (await waitForStatus("running")).info!.processId;
    await vscode.commands.executeCommand("apimLocal.restart");
    const second = (await waitForStatus("running")).info!.processId;
    assert.notStrictEqual(first, second);
    assert.ok(!isRunning(first));
  });

  test("reports a gateway that stops unexpectedly", async () => {
    const pid = api.controller.current.info!.processId;
    const errored = waitForStatus("error", 15000);
    process.kill(pid, "SIGKILL");
    const s = await errored;
    assert.match(s.message ?? "", /stopped unexpectedly/);
  });

  // Needs Docker and an image in APIM_LOCAL_DOCKER_IMAGE; CI's Linux job builds one.
  suite("docker", function () {
    const image = process.env.APIM_LOCAL_DOCKER_IMAGE;
    const config = () => vscode.workspace.getConfiguration("apimLocal");
    const folder = () => vscode.workspace.workspaceFolders![0].uri.fsPath;
    const docker = (...args: string[]) => execFileSync("docker", args, { encoding: "utf8" }).trim();

    suiteSetup(async function () {
      if (!image) this.skip();
      await api.controller.stop();
      await config().update("mode", "docker", vscode.ConfigurationTarget.Workspace);
      await config().update("docker.image", image, vscode.ConfigurationTarget.Workspace);
    });

    suiteTeardown(async () => {
      if (!image) return;
      await api.controller.stop();
      for (const key of ["mode", "docker.image", "docker.composeFile"]) await config().update(key, undefined, vscode.ConfigurationTarget.Workspace);
    });

    test("starts a container on a free port", async () => {
      const generated = path.join(folder(), ".apim-local", "generated");
      fs.rmSync(generated, { recursive: true, force: true });
      await vscode.commands.executeCommand("apimLocal.start");
      const s = await waitForStatus("running");
      assert.strictEqual(s.mode, "docker");
      assert.strictEqual(s.info?.inContainer, true);
      assert.ok(s.port && s.port !== 8080, `published on ${s.port}`);
      assert.strictEqual(docker("ps", "--filter", `name=${containerName(folder())}`, "--format", "{{.Ports}}"), `127.0.0.1:${s.port}->8080/tcp`);
    });

    test("generated sources land in the workspace", () => {
      const generated = path.join(folder(), ".apim-local", "generated");
      const files = fs.readdirSync(generated, { recursive: true }).map(String).filter(f => f.endsWith(".g.cs"));
      assert.ok(files.length > 0, `no .g.cs files in ${generated}`);
      if (process.platform === "linux") assert.strictEqual(fs.statSync(path.join(generated, files[0])).uid, process.getuid!(), "owned by the host user");
    });

    test("stop removes the container", async () => {
      await vscode.commands.executeCommand("apimLocal.stop");
      assert.strictEqual(docker("ps", "--all", "--quiet", "--filter", `name=${containerName(folder())}`), "");
    });

    test("starts and stops with a compose file", async () => {
      await config().update("docker.composeFile", "docker-compose.test.yml", vscode.ConfigurationTarget.Workspace);
      await vscode.commands.executeCommand("apimLocal.start");
      const s = await waitForStatus("running");
      assert.strictEqual(s.info?.inContainer, true);
      await assert.rejects(new GatewayClient(s.baseUrl!).info(), /management key/, "the compose file passes the extension's key");
      await vscode.commands.executeCommand("apimLocal.stop");
      const file = path.join(folder(), "docker-compose.test.yml");
      assert.strictEqual(docker("compose", "--file", file, "ps", "--all", "--quiet"), "");
    });
  });

  suite("Aspire", () => {
    const key = "aspire-test-key";
    let gateway: ChildProcess;
    let url: string;
    let file: string;
    const root = () => vscode.workspace.workspaceFolders![0].uri.fsPath;
    const artifacts = () => path.resolve(root(), "../../../config");
    const entry = () => ({ name: "apim", url, managementKey: key, mode: "tool" as const, processId: gateway.pid, artifactsPath: artifacts() });

    async function waitFor(done: () => boolean, what: string): Promise<void> {
      for (const deadline = Date.now() + 20000; !done(); await new Promise(r => setTimeout(r, 50))) {
        if (Date.now() > deadline) throw new Error(`Timed out waiting for ${what}.`);
      }
    }

    suiteSetup(async () => {
      gateway = spawn("dotnet", [process.env.APIM_LOCAL_GATEWAY!, "--port", "0", "--artifacts", artifacts()],
        { stdio: ["ignore", "pipe", "inherit"], env: { ...process.env, Gateway__ManagementKey: key } });
      url = await new Promise<string>((resolve, reject) => {
        const timer = setTimeout(() => reject(new Error("The gateway didn't start.")), 60000);
        let buffer = "";
        gateway.stdout!.on("data", d => {
          buffer += d;
          const info = buffer.split("\n").map(parseReadyLine).find(Boolean);
          if (info) { clearTimeout(timer); resolve(info.url); }
        });
      });
    });

    suiteTeardown(() => {
      gateway?.kill();
      if (file) fs.rmSync(file, { force: true });
    });

    test("finds the gateway and attaches with the key from the file", async () => {
      assert.strictEqual(api.controller.aspireGateways.current.length, 0);
      file = writeAspireFile(root(), entry());
      await waitFor(() => api.controller.aspireGateways.current.length === 1, "the gateway to be found");

      await vscode.commands.executeCommand("apimLocal.attachAspire");
      const s = await waitForStatus("running");
      assert.strictEqual(s.aspire, "apim");
      assert.strictEqual(s.baseUrl, url);
      assert.strictEqual(s.info?.processId, gateway.pid);
      assert.ok((api.controller.config?.apis ?? []).length > 0, "the views have the gateway's configuration");
    });

    test("Debug Gateway doesn't choose a gateway on other artifacts", async () => {
      const config = () => vscode.workspace.getConfiguration("apimLocal");
      const saved = config().inspect("artifactsPath")?.workspaceValue;
      try {
        await config().update("artifactsPath", artifacts(), vscode.ConfigurationTarget.Workspace);
        assert.deepStrictEqual(api.controller.ownAspireGateways().map(g => g.url), [url]);
        await config().update("artifactsPath", root(), vscode.ConfigurationTarget.Workspace);
        assert.deepStrictEqual(api.controller.ownAspireGateways(), []);
      } finally {
        await config().update("artifactsPath", saved, vscode.ConfigurationTarget.Workspace);
      }
    });

    test("restart attaches again", async () => {
      await vscode.commands.executeCommand("apimLocal.restart");
      assert.strictEqual((await waitForStatus("running")).aspire, "apim");
    });

    test("disconnects when Aspire removes the gateway, and leaves the process to Aspire", async () => {
      fs.rmSync(file);
      const s = await waitForStatus("stopped", 20000);
      assert.strictEqual(s.aspire, undefined);
      await waitFor(() => api.controller.aspireGateways.current.length === 0, "the gateway to be forgotten");
      assert.ok(isRunning(gateway.pid!));
    });

    test("disconnects when the gateway dies and its AppHost can't remove it", async () => {
      file = writeAspireFile(root(), entry());
      await waitFor(() => api.controller.aspireGateways.current.length === 1, "the gateway to be found");
      await vscode.commands.executeCommand("apimLocal.attachAspire");
      await waitForStatus("running");
      gateway.kill();
      await waitForStatus("stopped", 20000);
      await waitFor(() => api.controller.aspireGateways.current.length === 0, "the gateway to be forgotten");
      assert.strictEqual(api.controller.aspireGateways.listed.length, 1, "the file still lists it");
    });

    test("doesn't offer a gateway that a crashed AppHost left in the file", async () => {
      file = writeAspireFile(root(), { ...entry(), url: "http://127.0.0.1:9" });
      await waitFor(() => api.controller.aspireGateways.listed.length === 1, "the file to be read");
      await new Promise(r => setTimeout(r, 500));
      assert.strictEqual(api.controller.aspireGateways.current.length, 0);
    });
  });

  suite("attach", () => {
    let gateway: ChildProcess;
    let url: string;

    suiteSetup(async () => {
      // A gateway started outside the extension, as from a terminal.
      gateway = spawn("dotnet", [process.env.APIM_LOCAL_GATEWAY!, "--port", "0",
        "--artifacts", vscode.Uri.joinPath(vscode.workspace.workspaceFolders![0].uri, "../../../config").fsPath], { stdio: ["ignore", "pipe", "inherit"] });
      url = await new Promise<string>((resolve, reject) => {
        const timer = setTimeout(() => reject(new Error("The gateway didn't start.")), 60000);
        let buffer = "";
        gateway.stdout!.on("data", d => {
          buffer += d;
          for (const line of buffer.split("\n")) {
            const info = parseReadyLine(line);
            if (info) { clearTimeout(timer); resolve(info.url); }
          }
        });
      });
    });

    suiteTeardown(() => { gateway?.kill(); });

    test("attaches by URL", async () => {
      await vscode.commands.executeCommand("apimLocal.attach", url);
      const s = await waitForStatus("running");
      assert.strictEqual(s.mode, "attach");
      assert.strictEqual(s.baseUrl, url);
      assert.strictEqual(s.info?.processId, gateway.pid);
    });

    test("stop only disconnects", async () => {
      await vscode.commands.executeCommand("apimLocal.stop");
      assert.strictEqual(api.controller.current.status, "stopped");
      assert.ok(isRunning(gateway.pid!), "the attached gateway keeps running");
    });
  });
});
