import * as assert from "assert";
import { execFileSync } from "child_process";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import * as vscode from "vscode";
import type { Status } from "../../controller";
import { RequestDetail, toCurl, toHttpFile } from "../../core/requests";
import { samePath } from "../../core/sources";
import type { ApimLocalApi } from "../../extension";
import { HttpRequest, parseHttpFile } from "../httpText";

/** A response, as the gateway's client response stage or as a replay sees it. */
interface Result { status: number; body: unknown }

/**
 * Exported and copied requests replay against the gateway with the same result: the same status, and
 * the same response body apart from values made fresh for each request, such as IDs and times.
 */
suite("Export and replay requests", function () {
  this.timeout(120000);
  let api: ApimLocalApi;
  let baseUrl: string;
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-export-"));

  const waitFor = (status: Status) => new Promise<void>((resolve, reject) => {
    if (api.controller.current.status === status) return resolve();
    const timer = setTimeout(() => { sub.dispose(); reject(new Error(`The gateway didn't reach ${status}.`)); }, 90000);
    const sub = api.controller.onDidChangeState(s => { if (s.status === status) { clearTimeout(timer); sub.dispose(); resolve(); } });
  });
  /** A body without values that differ on every request, such as IDs and times. */
  const stable = (text: string | null | undefined): unknown => {
    if (!text) return text ?? null;
    try {
      return JSON.parse(text, (k, v) => /request-?id|correlation-?id|time|date|timestamp|iat|exp|nbf|jti|traceparent/i.test(k) ? "<varies>" : v);
    } catch {
      return text;
    }
  };
  /** Sends an operation with Send Request and returns its detail and result. */
  const send = async (op: string, extra: Record<string, unknown> = {}) => {
    const sent = await vscode.commands.executeCommand<{ id?: string; status: number }>("apimLocal.sendRequest",
      { api: "shop", op, subscription: "local-dev", token: true, show: false, ...extra });
    assert.ok(sent?.id, "The request has an ID.");
    const detail: RequestDetail = await api.controller.gateway!.requestDetail(sent.id);
    assert.ok(detail.clientRequest && detail.clientResponse, "The gateway recorded the request and response.");
    return { detail, result: { status: detail.clientResponse.status!, body: stable(detail.clientResponse.body) } as Result };
  };
  const fetchRequest = async (r: HttpRequest): Promise<Result> => {
    const res = await fetch(r.url, { method: r.method, headers: r.headers, body: r.body });
    return { status: res.status, body: stable(await res.text()) };
  };

  // The sample's backend is the gateway's own echo endpoint on port 8080, so the gateway runs there.
  const config = () => vscode.workspace.getConfiguration("apimLocal");
  let savedPort: unknown;

  suiteSetup(async () => {
    api = await vscode.extensions.getExtension<ApimLocalApi>("jgarverick.apim-local")!.activate();
    await api.controller.stop();
    savedPort = config().inspect("port")?.workspaceValue;
    await config().update("port", 8080, vscode.ConfigurationTarget.Workspace);
    await api.controller.start();
    await waitFor("running");
    baseUrl = api.controller.current.baseUrl!;
  });

  suiteTeardown(async () => {
    await api?.controller.stop();
    await config().update("port", savedPort, vscode.ConfigurationTarget.Workspace);
    await vscode.commands.executeCommand("workbench.action.closeAllEditors");
    fs.rmSync(dir, { recursive: true, force: true });
  });

  test("Copy as .http replays a GET with the same result", async () => {
    const { detail, result } = await send("get-order", { params: { orderId: "42" } });
    assert.strictEqual(result.status, 200);
    const [request] = parseHttpFile(toHttpFile(detail.clientRequest!, baseUrl));
    assert.deepStrictEqual(await fetchRequest(request), result);
  });

  test("Copy as .http replays a POST with its body", async () => {
    const { detail, result } = await send("create-order", { body: '{"sku":"A-1","quantity":2}' });
    assert.strictEqual(result.status, 201, "The sample's outbound policy sets 201 Created.");
    const [request] = parseHttpFile(toHttpFile(detail.clientRequest!, baseUrl));
    assert.strictEqual(request.body, '{"sku":"A-1","quantity":2}');
    assert.deepStrictEqual(await fetchRequest(request), result);
  });

  test("Copy as curl replays with the same result", async function () {
    // The command uses POSIX shell quoting, for macOS, Linux, Git Bash, and WSL.
    if (process.platform === "win32") this.skip();
    const { detail, result } = await send("get-order", { params: { orderId: "42" } });
    assert.strictEqual(result.status, 200);
    const out = execFileSync("sh", ["-c", `${toCurl(detail.clientRequest!, baseUrl)} --silent --write-out '\\n%{http_code}'`], { encoding: "utf8" });
    const at = out.lastIndexOf("\n");
    assert.deepStrictEqual({ status: Number(out.slice(at + 1)), body: stable(out.slice(0, at)) }, result);
  });

  test("an exported operation replays with the same result as Send Request", async () => {
    const { result } = await send("get-order", { params: { orderId: "42" } });
    assert.strictEqual(result.status, 200);
    const file = await vscode.commands.executeCommand<string>("apimLocal.exportHttpFile",
      { api: "shop", operations: ["get-order"], subscription: "local-dev", token: true, file: path.join(dir, "get-order.http") });
    assert.strictEqual(file, path.join(dir, "get-order.http"));
    const text = fs.readFileSync(file, "utf8");
    assert.match(text, /^@orderId = 42$/m, "The parameter comes from the last request sent.");
    const requests = parseHttpFile(text);
    assert.strictEqual(requests.length, 1);
    assert.deepStrictEqual(await fetchRequest(requests[0]), result);
    // VS Code reports a lower-case drive letter on Windows.
    const open = vscode.window.activeTextEditor?.document.uri.fsPath ?? "";
    assert.ok(samePath(open, file), `The file opens after the export: ${open}`);
  });

  test("an exported API has every operation, and each one succeeds", async () => {
    const file = (await vscode.commands.executeCommand<string>("apimLocal.exportHttpFile",
      { api: "shop", subscription: "local-dev", token: true, file: path.join(dir, "shop.http") }))!;
    const requests = parseHttpFile(fs.readFileSync(file, "utf8"));
    assert.deepStrictEqual(requests.map(r => r.method).sort(), ["GET", "GET", "POST"]);
    const statuses = await Promise.all(requests.map(async r => `${r.method} ${new URL(r.url).pathname} ${(await fetchRequest(r)).status}`));
    // The sample's create-order policy accepts any JSON body, so the exported {} is created too.
    assert.deepStrictEqual(statuses.sort(), ["GET /shop/orders/42 200", "GET /shop/products 200", "POST /shop/orders 201"]);
  });

  test("without a key, the exported request is rejected like any request without one", async () => {
    const file = (await vscode.commands.executeCommand<string>("apimLocal.exportHttpFile",
      { api: "shop", operations: ["get-order"], subscription: "none", token: false, file: path.join(dir, "nokey.http") }))!;
    const [request] = parseHttpFile(fs.readFileSync(file, "utf8"));
    assert.strictEqual((await fetchRequest(request)).status, 401);
  });
});
