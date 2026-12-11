import * as vscode from "vscode";
import { GatewayController } from "../controller";
import { ApiInfo, OperationInfo, operationLabel, operationRequest, subscriptionsFor, templateParams } from "../core/operations";
import { sendAndShow } from "../editors/requestDetail";

/** What `apimLocal.sendRequest` takes from a tree item or a caller. Anything missing is asked for. */
export interface SendRequestArgs {
  api?: ApiInfo | string;
  op?: OperationInfo | string;
  params?: Record<string, string>;
  /** A subscription name, or "none" for no key. */
  subscription?: string;
  /** True to mint a dev token, false for none. */
  token?: boolean | Record<string, unknown>;
  body?: string;
  /** False to skip opening the request's detail. */
  show?: boolean;
}

/** Where the last request to each operation is remembered, by `<api id>/<operation id>`. */
export const REMEMBERED_REQUESTS = "apimLocal.sendRequest.last";
export interface RememberedRequest { params?: Record<string, string>; subscription?: string; token?: boolean }
const MEMO = REMEMBERED_REQUESTS;

/**
 * Sends a request to an operation: picks the operation, fills its template parameters, chooses a
 * subscription key, optionally mints a dev token, and opens the request's detail with the response and
 * its trace. The API's version goes in the header or query string it's versioned by.
 */
export async function sendRequest(controller: GatewayController, memento: vscode.Memento, args: SendRequestArgs = {}): Promise<{ id?: string; status: number } | undefined> {
  const client = controller.gateway;
  const config = controller.config;
  if (!client || !config) {
    void vscode.window.showInformationMessage("Start the gateway to send requests.");
    return undefined;
  }
  const apis = config.apis ?? [];
  let api = typeof args.api === "string" ? apis.find(a => a.id === args.api) : args.api;
  let op = api && (typeof args.op === "string" ? api.operations.find(o => o.id === args.op) : args.op);

  if (!api || !op) {
    const picks = apis.flatMap(a => a.operations.map(o => ({
      label: operationLabel(o),
      description: `${a.displayName}${a.isCurrent ? "" : ` · rev ${a.revision}`}${a.version ? ` · ${a.version}` : ""}`,
      detail: o.name,
      api: a, op: o,
    })));
    const pick = await vscode.window.showQuickPick(picks, { title: "Send a request", placeHolder: "Choose an operation", matchOnDescription: true, matchOnDetail: true });
    if (!pick) return undefined;
    api = pick.api;
    op = pick.op;
  }

  const last = memento.get<Record<string, RememberedRequest>>(MEMO, {});
  const remembered = last[`${api.id}/${op.id}`] ?? {};

  const params: Record<string, string> = { ...args.params };
  for (const name of templateParams(op.urlTemplate)) {
    if (params[name] !== undefined) continue;
    const value = await vscode.window.showInputBox({ title: `${operationLabel(op)}`, prompt: `Value for {${name}}`, value: remembered.params?.[name] ?? "", ignoreFocusOut: true });
    if (value === undefined) return undefined;
    params[name] = value;
  }

  const headers: Record<string, string> = {};
  let subscription = args.subscription;
  if (subscription === undefined && api.subscriptionRequired) {
    const subs = subscriptionsFor(api, config.subscriptions ?? []);
    const items = [
      ...subs.map(s => ({ label: s.displayName || s.name, description: `${s.scope} · ${s.key}`, name: s.name })),
      { label: "No subscription key", description: "See how the gateway rejects it", name: "none" },
    ].sort((a, b) => Number(b.name === remembered.subscription) - Number(a.name === remembered.subscription));
    const pick = await vscode.window.showQuickPick(items, { title: operationLabel(op), placeHolder: "Choose a subscription key" });
    if (!pick) return undefined;
    subscription = pick.name;
  }
  const key = subscription && subscription !== "none" ? config.subscriptions?.find(s => s.name === subscription)?.key : undefined;
  if (key) headers[api.subscriptionKeyHeaderName || "Ocp-Apim-Subscription-Key"] = key;

  let token = args.token;
  if (token === undefined && config.canMintTokens) {
    const items = [
      { label: "Mint a dev token", description: `aud ${config.tokenDefaults?.aud ?? ""}`, value: true },
      { label: "No token", value: false },
    ].sort((a, b) => Number(b.value === (remembered.token ?? true)) - Number(a.value === (remembered.token ?? true)));
    const pick = await vscode.window.showQuickPick(items, { title: operationLabel(op), placeHolder: "Add a bearer token?" });
    if (!pick) return undefined;
    token = pick.value;
  }
  if (token) {
    const claims = typeof token === "object" ? token : { sub: "local-dev" };
    headers.Authorization = "Bearer " + await client.mintToken(claims);
  }

  let body = args.body;
  // Callers that name the operation by ID (tests, other extensions) get no prompt for the body.
  const interactive = typeof args.api !== "string";
  if (body === undefined && interactive && ["POST", "PUT", "PATCH"].includes(op.method.toUpperCase())) {
    body = await vscode.window.showInputBox({ title: operationLabel(op), prompt: "Request body (JSON), or leave it empty", ignoreFocusOut: true });
    if (body === undefined) return undefined;
  }
  if (body) headers["Content-Type"] ??= /^\s*[[{]/.test(body) ? "application/json" : "text/plain";

  const target = operationRequest(api, op, params, client.baseUrl);
  await memento.update(MEMO, { ...last, [`${api.id}/${op.id}`]: { params, subscription, token: !!token } });
  return sendAndShow(controller, op.method.toUpperCase(), target.url, { ...target.headers, ...headers }, body || undefined, args.show ?? true);
}

/** Mints a dev token with the subject and roles you enter, and copies it. */
export async function mintToken(controller: GatewayController, memento: vscode.Memento): Promise<string | undefined> {
  const client = controller.gateway;
  if (!client) {
    void vscode.window.showInformationMessage("Start the gateway to mint tokens.");
    return undefined;
  }
  if (controller.config && controller.config.canMintTokens === false) {
    void vscode.window.showWarningMessage("This gateway can't mint tokens. Set a dev signing key in apim-local.yaml.");
    return undefined;
  }
  const sub = await vscode.window.showInputBox({ title: "Mint a dev token", prompt: "Subject (sub)", value: memento.get("apimLocal.mintToken.sub", "local-dev"), ignoreFocusOut: true });
  if (sub === undefined) return undefined;
  const roles = await vscode.window.showInputBox({ title: "Mint a dev token", prompt: "Roles, separated by commas, or leave it empty", value: memento.get("apimLocal.mintToken.roles", ""), ignoreFocusOut: true });
  if (roles === undefined) return undefined;
  await memento.update("apimLocal.mintToken.sub", sub);
  await memento.update("apimLocal.mintToken.roles", roles);
  const list = roles.split(",").map(r => r.trim()).filter(Boolean);
  try {
    const token = await client.mintToken({ sub, claims: list.length ? { roles: list } : {} });
    await vscode.env.clipboard.writeText(token);
    void vscode.window.showInformationMessage(`Copied a dev token for ${sub}${list.length ? ` with roles ${list.join(", ")}` : ""}. It expires in an hour.`);
    return token;
  } catch (err) {
    void vscode.window.showErrorMessage(`Couldn't mint a token: ${err instanceof Error ? err.message : String(err)}`);
    return undefined;
  }
}
