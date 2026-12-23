import * as assert from "assert";
import { execFileSync, spawn } from "child_process";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import * as vscode from "vscode";
import { SESSION_NAME } from "../../core/debugConfig";
import { samePath } from "../../core/sources";
import { parseReadyLine } from "../../core/ready";
import type { ApimLocalApi } from "../../extension";
import { writeAspireFile } from "../aspireFile";

/**
 * M3: debugging policy expressions with the C# extension's debugger, against a copy of the sample
 * artifacts. Breakpoints go in the policy XML, including a fragment, and must keep working after a hot
 * reload. Set APIM_LOCAL_DOCKER_IMAGE to also debug a gateway in a container.
 */
suite("APIM Local debugging", function () {
  this.timeout(180000);
  let api: ApimLocalApi;
  let root: string;
  const stops: { threadId: number; reason: string }[] = [];
  /** Lines the debugger has verified, as "path:line". */
  const verified = new Set<string>();
  const keys = ["artifactsPath", "localSettingsPath", "port", "mode", "docker.image"] as const;
  const saved: Record<string, unknown> = {};
  const config = () => vscode.workspace.getConfiguration("apimLocal");
  const repo = () => path.resolve(vscode.workspace.workspaceFolders![0].uri.fsPath, "../../..");
  const operationPolicy = () => path.join(root, "artifacts", "apis", "shop", "operations", "get-order", "policy.xml");
  const fragment = () => path.join(root, "artifacts", "policy fragments", "require-jwt", "policy.xml");
  const lineOf = (file: string, text: string) => fs.readFileSync(file, "utf8").split(/\r?\n/).findIndex(l => l.includes(text));

  async function waitFor<T>(get: () => T | undefined | false, what: string, timeoutMs = 60000): Promise<T> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const value = get();
      if (value) return value;
      if (Date.now() > deadline) throw new Error(`Timed out waiting for ${what}.`);
      await new Promise(r => setTimeout(r, 100));
    }
  }

  /** Adds a breakpoint and waits until the debugger has bound it, so a request right after stops there. */
  async function breakAt(file: string, line: number): Promise<void> {
    verified.clear();
    vscode.debug.addBreakpoints([new vscode.SourceBreakpoint(new vscode.Location(vscode.Uri.file(file), new vscode.Position(line, 0)))]);
    await waitFor(() => verified.has(`line:${line + 1}`), `the breakpoint at line ${line + 1} to bind`, 30000);
  }

  /** Sends a request without waiting: it doesn't finish while the debugger holds it at a breakpoint. */
  function send(orderId: string): Thenable<{ status: number }> {
    return vscode.commands.executeCommand("apimLocal.sendRequest", { api: "shop", op: "get-order", params: { orderId }, subscription: "local-dev", token: { sub: "debug-test" }, show: false });
  }

  /** Waits for the debugger to stop, and returns the top frame and the value of an expression in it. */
  async function stopped(expression?: string): Promise<{ file: string; line: number; value?: string; threadId: number }> {
    const stop = await waitFor(() => stops.shift(), "the debugger to stop");
    if (process.env.APIM_LOCAL_DEBUG_TRACE) {
      const t = await api.debugger.activeSession!.customRequest("stackTrace", { threadId: stop.threadId, levels: 3 });
      console.log("STOP", stop.reason, JSON.stringify(t.stackFrames.map((f: { name: string; line: number; source?: { path?: string } }) => `${f.name} ${f.source?.path}:${f.line}`)));
    }
    const session = api.debugger.activeSession!;
    const trace = await session.customRequest("stackTrace", { threadId: stop.threadId, levels: 1 });
    const frame = trace.stackFrames[0];
    const value = expression ? (await session.customRequest("evaluate", { expression, frameId: frame.id, context: "watch" })).result : undefined;
    return { file: frame.source?.path ?? "", line: frame.line, value, threadId: stop.threadId };
  }

  async function resume(threadId: number): Promise<void> {
    await api.debugger.activeSession!.customRequest("continue", { threadId });
  }

  suiteSetup(async function () {
    this.timeout(600000);
    const csharp = vscode.extensions.getExtension("ms-dotnettools.csharp");
    assert.ok(csharp, "The C# extension is installed in the test instance.");
    const t0 = Date.now();
    try { await csharp.activate(); console.log(`C# extension activated in ${Date.now() - t0} ms`); }
    catch (err) { console.log(`C# extension failed to activate after ${Date.now() - t0} ms: ${err}`); throw err; }
    api = await vscode.extensions.getExtension<ApimLocalApi>("jgarverick.apim-local")!.activate();
    vscode.debug.registerDebugAdapterTrackerFactory("coreclr", {
      createDebugAdapterTracker: () => ({
        onDidSendMessage: (m: { type: string; event?: string; command?: string; body?: { threadId: number; reason: string } }) => {
          if (m.type === "event" && m.event === "stopped" && m.body) stops.push(m.body);
          // vsdbg confirms a binding in the setBreakpoints response or in a later breakpoint event.
          type Bp = { verified: boolean; line?: number };
          const body = m.body as unknown as { breakpoint?: Bp; breakpoints?: Bp[] } | undefined;
          const bps = m.type === "event" && m.event === "breakpoint" ? [body?.breakpoint] : m.type === "response" && m.command === "setBreakpoints" ? body?.breakpoints ?? [] : [];
          for (const bp of bps) if (bp?.verified && bp.line) verified.add(`line:${bp.line}`);
          if (process.env.APIM_LOCAL_DEBUG_TRACE && ((m.type === "response" && m.command === "setBreakpoints") || (m.type === "event" && m.event === "breakpoint"))) console.log("DAP<", JSON.stringify(m.body).slice(0, 400));
        },
        onWillReceiveMessage: (m: { type: string; command?: string; arguments?: unknown }) => {
          if (process.env.APIM_LOCAL_DEBUG_TRACE && m.type === "request" && m.command === "setBreakpoints") console.log("DAP>", JSON.stringify(m.arguments).slice(0, 400));
        },
      }),
    });

    root = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-debug-")));
    fs.cpSync(path.join(repo(), "config"), path.join(root, "artifacts"), { recursive: true });
    fs.copyFileSync(path.join(repo(), "apim-local.yaml"), path.join(root, "apim-local.yaml"));
    // Give the fragment an expression, so a breakpoint has something to stop in.
    fs.writeFileSync(fragment(), fs.readFileSync(fragment(), "utf8").replace("<fragment>",
      '<fragment>\n  <set-header name="x-from-fragment" exists-action="override">\n    <value>@("fragment-" + context.Request.Method)</value>\n  </set-header>'));
    for (const key of keys) saved[key] = config().inspect(key)?.workspaceValue;
    await config().update("artifactsPath", path.join(root, "artifacts"), vscode.ConfigurationTarget.Workspace);
    await config().update("localSettingsPath", path.join(root, "apim-local.yaml"), vscode.ConfigurationTarget.Workspace);
    await config().update("port", 8080, vscode.ConfigurationTarget.Workspace);
  });

  teardown(function () {
    if (!process.env.APIM_LOCAL_DEBUG_TRACE) return;
    const bps = vscode.debug.breakpoints.filter((b): b is vscode.SourceBreakpoint => b instanceof vscode.SourceBreakpoint).map(b => `${path.basename(path.dirname(b.location.uri.fsPath))}:${b.location.range.start.line + 1}`);
    const open = vscode.workspace.textDocuments.filter(d => d.uri.scheme === "file" && d.uri.fsPath.endsWith("policy.xml")).map(d => `${path.basename(path.dirname(d.uri.fsPath))}${d.isDirty ? "*" : ""}`);
    console.log(`AFTER "${this.currentTest?.title}": breakpoints ${bps.join(", ")}; open ${open.join(", ")}`);
  });

  suiteTeardown(async () => {
    vscode.debug.removeBreakpoints(vscode.debug.breakpoints);
    await api?.controller.stop();
    for (const key of keys) await config().update(key, saved[key], vscode.ConfigurationTarget.Workspace);
    // On Windows the stopped gateway can hold its generated files for a moment.
    if (root) fs.rmSync(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 });
  });

  test("Debug Gateway starts the gateway and attaches the debugger", async () => {
    const result = await vscode.commands.executeCommand("apimLocal.debug");
    assert.strictEqual(result, "attached");
    await waitFor(() => vscode.debug.activeDebugSession?.name === SESSION_NAME && api.debugger.activeSession, "the debug session");
    assert.strictEqual(api.controller.current.status, "running");
  });

  test("a breakpoint in the policy XML stops in that expression, with its values", async () => {
    const line = lineOf(operationPolicy(), 'set-variable name="orderId"');
    await breakAt(operationPolicy(), line);
    const response = send("42");
    const stop = await stopped('context.Request.MatchedParameters["orderId"]');
    assert.ok(samePath(stop.file, operationPolicy()), stop.file);
    assert.strictEqual(stop.line, line + 1);
    assert.strictEqual(stop.value, '"42"');
    await resume(stop.threadId);
    assert.strictEqual((await response).status, 200);
  });

  test("a breakpoint in a fragment stops in the fragment", async () => {
    const line = lineOf(fragment(), '@("fragment-"');
    await breakAt(fragment(), line);
    const response = send("7");
    const first = await stopped();
    assert.ok(samePath(first.file, fragment()), `stopped in ${first.file}`);
    assert.strictEqual(first.line, line + 1);
    await resume(first.threadId);
    // The operation's breakpoint is next in the same request.
    const second = await stopped();
    assert.ok(samePath(second.file, operationPolicy()));
    await resume(second.threadId);
    assert.strictEqual((await response).status, 200);
    vscode.debug.removeBreakpoints(vscode.debug.breakpoints.filter(b => b instanceof vscode.SourceBreakpoint && samePath(b.location.uri.fsPath, fragment())));
  });

  test("after a hot reload, the same breakpoint stops in the new code without restarting the session", async () => {
    const session = api.debugger.activeSession;
    const generation = api.controller.config?.expressionGeneration ?? 0;
    const file = operationPolicy();
    // Edit and save in the editor, the way you would; breakpoints follow editor edits.
    const doc = await vscode.workspace.openTextDocument(vscode.Uri.file(file));
    const at = doc.getText().indexOf('context.Request.MatchedParameters["orderId"]') + 'context.Request.MatchedParameters["orderId"]'.length;
    const edit = new vscode.WorkspaceEdit();
    edit.insert(doc.uri, doc.positionAt(at), ' + "-reloaded"');
    await vscode.workspace.applyEdit(edit);
    await doc.save();
    await waitFor(() => (api.controller.config?.expressionGeneration ?? 0) > generation, "the reload");
    const response = send("9");
    const stop = await stopped('context.Request.MatchedParameters["orderId"] + "-reloaded"');
    assert.ok(samePath(stop.file, file));
    assert.strictEqual(stop.value, '"9-reloaded"');
    assert.strictEqual(api.debugger.activeSession, session, "the same debug session");
    await resume(stop.threadId);
    assert.strictEqual((await response).status, 200);
  });

  test("stopping the gateway ends the debug session", async () => {
    await api.controller.stop();
    await waitFor(() => !api.debugger.activeSession && !vscode.debug.activeDebugSession, "the session to end", 20000);
  });

  test("a second debug session stops at the same breakpoint, on the same line", async () => {
    const line = lineOf(operationPolicy(), 'set-variable name="orderId"');
    verified.clear();
    assert.strictEqual(await vscode.commands.executeCommand("apimLocal.debug"), "attached");
    await waitFor(() => verified.size > 0, "the existing breakpoint to bind", 30000);
    const response = send("12");
    const stop = await stopped();
    assert.strictEqual(stop.line, line + 1);
    await resume(stop.threadId);
    assert.strictEqual((await response).status, 200);
    await api.controller.stop();
    await waitFor(() => !api.debugger.activeSession, "the session to end", 20000);
  });

  suite("in a container", function () {
    const image = process.env.APIM_LOCAL_DOCKER_IMAGE;

    suiteSetup(async function () {
      if (!image) this.skip();
      await config().update("mode", "docker", vscode.ConfigurationTarget.Workspace);
      await config().update("docker.image", image, vscode.ConfigurationTarget.Workspace);
    });

    test("Debug Gateway puts vsdbg in the container and attaches", async () => {
      const result = await vscode.commands.executeCommand("apimLocal.debug");
      assert.strictEqual(result, "attached");
      assert.strictEqual(api.controller.current.info?.inContainer, true);
      await waitFor(() => api.debugger.activeSession, "the debug session");
    });

    test("a breakpoint in a workspace policy file stops in the container", async () => {
      const line = lineOf(operationPolicy(), 'set-variable name="orderId"');
      vscode.debug.removeBreakpoints(vscode.debug.breakpoints);
      await breakAt(operationPolicy(), line);
      const response = send("11");
      const stop = await stopped("context.Request.Method");
      assert.ok(samePath(stop.file, operationPolicy()), `maps the container path to the workspace: ${stop.file}`);
      assert.strictEqual(stop.line, line + 1);
      assert.strictEqual(stop.value, '"GET"');
      await resume(stop.threadId);
      assert.strictEqual((await response).status, 200);
    });

    test("stopping the container ends the debug session", async () => {
      await api.controller.stop();
      await waitFor(() => !api.debugger.activeSession, "the session to end", 30000);
    });
  });

  suite("under Aspire", () => {
    const image = process.env.APIM_LOCAL_DOCKER_IMAGE;
    const key = "aspire-debug-key";
    const environment = () => ({
      Gateway__ManagementKey: key, Gateway__ExpressionSourceMapping: "policy",
      Gateway__ConfigPath: path.join(root, "artifacts"), Gateway__LocalSettingsPath: path.join(root, "apim-local.yaml"),
    });
    const workspace = () => vscode.workspace.workspaceFolders![0].uri.fsPath;
    let file: string | undefined;
    let cleanup: (() => void) | undefined;

    suiteSetup(async () => {
      await config().update("mode", saved.mode, vscode.ConfigurationTarget.Workspace);
    });

    teardown(async () => {
      if (file) fs.rmSync(file, { force: true });
      await api.controller.stop();
      cleanup?.();
      file = cleanup = undefined;
    });

    /** Debug Gateway attaches to the gateway in the file, instead of starting one, and stops at a breakpoint. */
    async function debugAndStop(url: string, orderId: string): Promise<void> {
      await waitFor(() => api.controller.aspireGateways.current.some(g => g.url === url), "the Aspire gateway");
      assert.strictEqual(await vscode.commands.executeCommand("apimLocal.debug"), "attached");
      assert.strictEqual(api.controller.current.aspire, "apim");
      assert.strictEqual(api.controller.current.baseUrl, url);
      await waitFor(() => api.debugger.activeSession, "the debug session");

      const line = lineOf(operationPolicy(), 'set-variable name="orderId"');
      vscode.debug.removeBreakpoints(vscode.debug.breakpoints);
      await breakAt(operationPolicy(), line);
      const response = send(orderId);
      const stop = await stopped("context.Request.Method");
      assert.ok(samePath(stop.file, operationPolicy()), stop.file);
      assert.strictEqual(stop.line, line + 1);
      assert.strictEqual(stop.value, '"GET"');
      await resume(stop.threadId);
      assert.strictEqual((await response).status, 200);
    }

    test("a breakpoint stops in a gateway that Aspire runs as a process", async () => {
      // The sample's backend is the gateway's own echo endpoint on port 8080.
      const gateway = spawn("dotnet", [process.env.APIM_LOCAL_GATEWAY!, "--port", "8080"],
        { stdio: ["ignore", "pipe", "inherit"], env: { ...process.env, ...environment() } });
      cleanup = () => gateway.kill();
      let output = "";
      gateway.stdout.on("data", d => { output += d; });
      const { url } = await waitFor(() => output.split("\n").map(parseReadyLine).find(Boolean), "the gateway to start");
      file = writeAspireFile(workspace(), { name: "apim", url, managementKey: key, mode: "tool", processId: gateway.pid, artifactsPath: path.join(root, "artifacts") });
      await debugAndStop(url, "21");
    });

    test("a breakpoint stops in a gateway that Aspire runs in a container", async function () {
      if (!image) this.skip();
      // The same mounts and variables as AddApimLocal, which CI's macOS and Windows runners have no Docker for.
      const env = environment();
      const containerId = execFileSync("docker", ["run", "--detach", "--rm", "--publish", "127.0.0.1::8080",
        "--mount", `type=bind,source=${root},target=${root}`, ...Object.entries(env).flatMap(([k, v]) => ["--env", `${k}=${v}`]), image!], { encoding: "utf8" }).trim();
      cleanup = () => { execFileSync("docker", ["rm", "--force", containerId]); };
      const url = `http://${execFileSync("docker", ["port", containerId, "8080/tcp"], { encoding: "utf8" }).trim().split(/\s+/)[0]}`;
      const up = async () => { try { return (await fetch(`${url}/_local/health`)).ok; } catch { return false; } };
      for (const deadline = Date.now() + 60000; !(await up()); await new Promise(r => setTimeout(r, 250))) {
        assert.ok(Date.now() < deadline, "The container's gateway didn't start.");
      }
      file = writeAspireFile(workspace(), { name: "apim", url, managementKey: key, mode: "container", containerId, artifactsPath: path.join(root, "artifacts") });
      await debugAndStop(url, "22");
    });
  });
});
