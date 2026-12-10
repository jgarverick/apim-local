import * as assert from "assert";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import * as vscode from "vscode";
import { samePath } from "../../core/sources";
import type { ApimLocalApi } from "../../extension";
import type { ApisNode } from "../../views/apisView";
import type { GatewayNode } from "../../views/gatewayView";

/**
 * M2: the views, effective policies, Problems, and sending requests, against a copy of the sample
 * artifacts in a temporary folder, so tests can break and fix policies without touching the repository.
 */
suite("APIM Local views", function () {
  this.timeout(120000);
  let api: ApimLocalApi;
  let root: string;
  // The sample's backend is the gateway's own echo endpoint on port 8080, so these tests use that port.
  const keys = ["artifactsPath", "localSettingsPath", "port"] as const;
  const saved: Record<string, unknown> = {};
  const config = () => vscode.workspace.getConfiguration("apimLocal");
  const repo = () => path.resolve(vscode.workspace.workspaceFolders![0].uri.fsPath, "../../..");
  const operationPolicy = () => path.join(root, "artifacts", "apis", "shop", "operations", "get-order", "policy.xml");

  async function waitFor<T>(get: () => T | undefined | false, what: string, timeoutMs = 20000): Promise<T> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const value = get();
      if (value) return value;
      if (Date.now() > deadline) throw new Error(`Timed out waiting for ${what}.`);
      await new Promise(r => setTimeout(r, 100));
    }
  }

  suiteSetup(async () => {
    api = await vscode.extensions.getExtension<ApimLocalApi>("jgarverick.apim-local")!.activate();
    await api.controller.stop();
    // The long name, as the gateway reports it: Windows runners give the temp folder an 8.3 short name.
    root = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-views-")));
    fs.cpSync(path.join(repo(), "config"), path.join(root, "artifacts"), { recursive: true });
    fs.copyFileSync(path.join(repo(), "apim-local.yaml"), path.join(root, "apim-local.yaml"));
    for (const key of keys) saved[key] = config().inspect(key)?.workspaceValue;
    await config().update("artifactsPath", path.join(root, "artifacts"), vscode.ConfigurationTarget.Workspace);
    await config().update("localSettingsPath", path.join(root, "apim-local.yaml"), vscode.ConfigurationTarget.Workspace);
    await config().update("port", 8080, vscode.ConfigurationTarget.Workspace);
    await vscode.commands.executeCommand("apimLocal.start");
    await waitFor(() => api.controller.current.status === "running" && api.controller.config, "the gateway", 90000);
  });

  suiteTeardown(async () => {
    await api?.controller.stop();
    for (const key of keys) await config().update(key, saved[key], vscode.ConfigurationTarget.Workspace);
    if (root) fs.rmSync(root, { recursive: true, force: true });
  });

  test("the APIs view lists APIs, revisions, operations, and products", () => {
    const apis = api.views.apis.getChildren() as Extract<ApisNode, { kind: "api" }>[];
    assert.deepStrictEqual(apis.map(a => a.api.id), ["shop", "shop;rev=2"]);
    const ops = api.views.apis.getChildren(apis[0]);
    assert.ok(ops.some(o => o.kind === "operation" && o.op.id === "get-order"));
    const item = api.views.apis.getTreeItem(ops.find(o => o.kind === "operation" && o.op.id === "get-order")!);
    assert.strictEqual(item.label, "GET /orders/{orderId}");
    assert.deepStrictEqual(api.views.apis.getChildren(ops[0]).map(p => p.kind === "product" && p.product), ["starter"]);
  });

  test("the Gateway view shows sources and subscriptions with keys", () => {
    const top = api.views.gateway.getChildren();
    assert.deepStrictEqual(top.map(n => n.kind), ["status", "sources", "generation", "subscriptions"]);
    const sources = api.views.gateway.getChildren(top[1]) as Extract<GatewayNode, { kind: "source" }>[];
    assert.ok(samePath(sources[0].path, path.join(root, "artifacts")), sources[0].path);
    const subs = api.views.gateway.getChildren(top[3]);
    const local = subs.find(s => s.kind === "subscription" && s.subscription.name === "local-dev")!;
    assert.match(String(api.views.gateway.getTreeItem(local).description), /^local-dev-key/);
  });

  test("the Policies view matches the run-time toggles", async () => {
    const client = api.controller.gateway!;
    await client.setToggles(["set-header"]);
    await api.views.policies.refresh();
    assert.strictEqual(api.views.policies.getTreeItem("set-header").checkboxState && (api.views.policies.getTreeItem("set-header").checkboxState as { state: vscode.TreeItemCheckboxState }).state, vscode.TreeItemCheckboxState.Unchecked);
    assert.strictEqual((api.views.policies.getTreeItem("cors").checkboxState as { state: vscode.TreeItemCheckboxState }).state, vscode.TreeItemCheckboxState.Checked);
    await client.setToggles([]);
    await api.views.policies.refresh();
  });

  test("the effective policy matches the gateway's, without source attributes", async () => {
    await vscode.commands.executeCommand("apimLocal.openEffectivePolicy", { kind: "operation", api: { id: "shop" }, op: { id: "get-order" } });
    const editor = await waitFor(() => vscode.window.activeTextEditor?.document.uri.scheme === "apim-local-policy" && vscode.window.activeTextEditor, "the effective policy");
    const text = editor.document.getText();
    assert.ok(!text.includes("__source"));
    const xml = await api.controller.gateway!.policy("shop", "get-order");
    const expected = xml.replace(/\r\n/g, "\n").replace(/\s__source="[^"]*"/g, "");
    assert.strictEqual(text.replace(/\r\n/g, "\n"), expected.endsWith("\n") ? expected : expected + "\n");
    assert.strictEqual(editor.document.languageId, "xml");
  });

  test("Go to Definition opens the source policy file and line", async () => {
    const doc = vscode.window.activeTextEditor!.document;
    const line = doc.getText().split("\n").findIndex(l => l.includes("<set-variable name=\"orderId\""));
    const locations = await vscode.commands.executeCommand<vscode.Location[]>("vscode.executeDefinitionProvider", doc.uri, new vscode.Position(line, 6));
    assert.strictEqual(locations.length, 1);
    assert.ok(samePath(locations[0].uri.fsPath, operationPolicy()), locations[0].uri.fsPath);
    const sourceLine = fs.readFileSync(operationPolicy(), "utf8").split(/\r?\n/).findIndex(l => l.includes("<set-variable name=\"orderId\""));
    assert.strictEqual(locations[0].range.start.line, sourceLine);
    assert.strictEqual(api.effectivePolicies.sourcesFor(doc.uri)?.[line], `apis/shop/operations/get-order/policy.xml:${sourceLine + 1}`);
  });

  test("a request sent from VS Code appears in the Requests view within a second", async () => {
    const sent = await vscode.commands.executeCommand<{ id?: string; status: number }>("apimLocal.sendRequest",
      { api: "shop", op: "get-order", params: { orderId: "42" }, subscription: "local-dev", token: { sub: "views-test" }, show: false });
    assert.strictEqual(sent.status, 200);
    assert.ok(sent.id);
    const t0 = Date.now();
    await waitFor(() => api.controller.requests.some(r => r.id === sent.id), "the request in the view", 1000);
    assert.ok(Date.now() - t0 < 1000);
    assert.strictEqual(api.views.requests.getChildren()[0].id, sent.id, "newest first");
  });

  test("the request detail opens with the trace and all four stages", async () => {
    const r = api.controller.requests[0];
    const detail = await api.controller.gateway!.requestDetail(r.id);
    assert.ok(detail.steps.length > 0);
    assert.ok(detail.clientRequest && detail.backend[0]?.request && detail.backend[0]?.response && detail.clientResponse);
    await vscode.commands.executeCommand("apimLocal.openRequest", r);
    const tab = await waitFor(() => vscode.window.tabGroups.all.flatMap(g => g.tabs).find(t => t.input instanceof vscode.TabInputWebview && t.label === "200 GET /shop/orders/42"), "the request tab");
    assert.ok(tab);
    await vscode.commands.executeCommand("workbench.action.closeActiveEditor");
  });

  test("replays a request", async () => {
    const r = api.controller.requests[0];
    const replayed = await vscode.commands.executeCommand<{ id?: string; status: number }>("apimLocal.replayRequest", r);
    assert.strictEqual(replayed.status, 200);
    assert.notStrictEqual(replayed.id, r.id);
    await waitFor(() => api.controller.requests[0]?.id === replayed.id, "the replayed request");
    await vscode.commands.executeCommand("workbench.action.closeActiveEditor");
  });

  test("filters requests", async () => {
    await vscode.commands.executeCommand("apimLocal.sendRequest", { api: "shop", op: "get-order", params: { orderId: "0" }, subscription: "local-dev", token: true, show: false });
    await waitFor(() => api.controller.requests.some(r => r.status === 404), "a 404");
    api.views.requests.setFilter("4xx");
    assert.ok(api.views.requests.visible().length > 0 && api.views.requests.visible().every(r => r.status >= 400 && r.status < 500));
    api.views.requests.setFilter("");
  });

  test("a compile error appears in Problems at the policy file and line, and fixing it clears it", async () => {
    const file = operationPolicy();
    const original = fs.readFileSync(file, "utf8");
    const lines = original.split(/\r?\n/);
    const line = lines.findIndex(l => l.includes('context.Request.MatchedParameters["orderId"]'));
    const uri = vscode.Uri.file(file);
    try {
      fs.writeFileSync(file, original.replace('context.Request.MatchedParameters["orderId"]', "context.Request.NoSuchProperty"));
      const diags = await waitFor(() => {
        const d = vscode.languages.getDiagnostics(uri).filter(x => x.source === "apim-local");
        return d.length > 0 && d;
      }, "the compile error");
      assert.strictEqual(diags[0].severity, vscode.DiagnosticSeverity.Error);
      assert.strictEqual(diags[0].range.start.line, line);
      assert.strictEqual(diags[0].code, "expression-compile");
      assert.match(diags[0].message, /NoSuchProperty/);
      assert.match(diags[0].relatedInformation?.[0]?.location.uri.fsPath ?? "", /\.g\.cs$/, "links to the generated code");
      assert.strictEqual(api.controller.current.errorCount, 1);
    } finally {
      fs.writeFileSync(file, original);
    }
    await waitFor(() => vscode.languages.getDiagnostics(uri).filter(x => x.source === "apim-local").length === 0, "the error to clear");
    assert.strictEqual(api.controller.current.errorCount, 0);
  });

  test("warnings show as warnings", async () => {
    const file = operationPolicy();
    const original = fs.readFileSync(file, "utf8");
    const uri = vscode.Uri.file(file);
    try {
      fs.writeFileSync(file, original.replace("<inbound>", "<inbound>\n    <unknown-policy />"));
      const diags = await waitFor(() => {
        const d = vscode.languages.getDiagnostics(uri).filter(x => x.source === "apim-local");
        return d.length > 0 && d;
      }, "the warning");
      assert.strictEqual(diags[0].severity, vscode.DiagnosticSeverity.Warning);
    } finally {
      fs.writeFileSync(file, original);
    }
    await waitFor(() => vscode.languages.getDiagnostics(uri).filter(x => x.source === "apim-local").length === 0, "the warning to clear");
  });

  test("open effective policies and the APIs view refresh after a reload", async () => {
    await vscode.commands.executeCommand("apimLocal.openEffectivePolicy", { kind: "operation", api: { id: "shop" }, op: { id: "get-order" } });
    const editor = await waitFor(() => vscode.window.activeTextEditor?.document.uri.scheme === "apim-local-policy" && vscode.window.activeTextEditor, "the effective policy");
    const file = operationPolicy();
    const original = fs.readFileSync(file, "utf8");
    try {
      fs.writeFileSync(file, original.replace("<inbound>", '<inbound>\n    <set-header name="x-refresh-test" exists-action="override"><value>yes</value></set-header>'));
      await waitFor(() => editor.document.getText().includes("x-refresh-test"), "the document to refresh");
    } finally {
      fs.writeFileSync(file, original);
    }
    await waitFor(() => !editor.document.getText().includes("x-refresh-test"), "the document to refresh again");
  });
});
