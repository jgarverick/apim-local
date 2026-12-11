import * as fs from "fs";
import * as path from "path";
import * as vscode from "vscode";
import { GatewayController } from "../controller";
import { operationsToHttpFile } from "../core/httpExport";
import { ApiInfo, OperationInfo, operationLabel, subscriptionsFor } from "../core/operations";
import { REMEMBERED_REQUESTS, RememberedRequest } from "./send";

/** What to export without asking, for tests and other extensions. */
export interface ExportHttpArgs {
  /** An API ID, or the API. */
  api?: string | ApiInfo;
  /** Operation IDs to export; all of the API's when left out. */
  operations?: string[];
  /** A subscription's name, or "none" for no key. */
  subscription?: string;
  /** Whether to mint a dev token for the file. */
  token?: boolean;
  /** Where to write the file, instead of asking. */
  file?: string;
}

type Target = { kind: "api"; api: ApiInfo } | { kind: "operation"; api: ApiInfo; op: OperationInfo };

/**
 * Exports an API's operations, or one operation, as a `.http` file with a subscription key and an
 * optional dev token, then opens it. Parameter values come from the last request sent to each
 * operation. Returns the file's path.
 */
export async function exportHttpFile(controller: GatewayController, memento: vscode.Memento, target?: Target, args: ExportHttpArgs = {}): Promise<string | undefined> {
  const client = controller.gateway;
  const config = controller.config;
  const baseUrl = controller.current.baseUrl;
  if (!client || !config || !baseUrl) {
    void vscode.window.showInformationMessage("Start the gateway to export requests.");
    return undefined;
  }
  const apis = config.apis ?? [];
  if (!target && args.api) {
    const api = typeof args.api === "string" ? apis.find(a => a.id === args.api) : args.api;
    if (api) target = { kind: "api", api };
  }
  if (!target) {
    const pick = await vscode.window.showQuickPick(apis.map(api => ({
      label: api.displayName, description: `/${api.route}${api.isCurrent ? "" : ` · rev ${api.revision}`}${api.version ? ` · ${api.version}` : ""}`, api,
    })), { title: "Export as .http file", placeHolder: "Choose an API to export" });
    if (!pick) return undefined;
    target = { kind: "api", api: pick.api };
  }
  const api = target.api;
  const operations = target.kind === "operation" ? [target.op]
    : args.operations ? api.operations.filter(o => args.operations!.includes(o.id)) : api.operations;
  const remembered = memento.get<Record<string, RememberedRequest>>(REMEMBERED_REQUESTS, {});
  const params = Object.assign({}, ...operations.map(o => remembered[`${api.id}/${o.id}`]?.params ?? {})) as Record<string, string>;
  const label = target.kind === "operation" ? operationLabel(target.op) : api.displayName;

  let subscription = args.subscription;
  if (subscription === undefined && api.subscriptionRequired) {
    const last = operations.map(o => remembered[`${api.id}/${o.id}`]?.subscription).find(Boolean);
    const items = [
      ...subscriptionsFor(api, config.subscriptions ?? []).map(s => ({ label: s.displayName || s.name, description: `${s.scope} · ${s.key}`, name: s.name })),
      { label: "No subscription key", description: "Add one to the file later", name: "none" },
    ].sort((a, b) => Number(b.name === last) - Number(a.name === last));
    const pick = await vscode.window.showQuickPick(items, { title: `Export ${label}`, placeHolder: "Choose a subscription key for the file" });
    if (!pick) return undefined;
    subscription = pick.name;
  }
  const key = subscription && subscription !== "none" ? config.subscriptions?.find(s => s.name === subscription)?.key ?? undefined : undefined;

  let withToken = args.token;
  if (withToken === undefined && config.canMintTokens) {
    const pick = await vscode.window.showQuickPick([
      { label: "Mint a dev token", description: "It expires, so mint a new one when requests start failing", value: true },
      { label: "No token", value: false },
    ], { title: `Export ${label}`, placeHolder: "Add a bearer token to the file?" });
    if (!pick) return undefined;
    withToken = pick.value;
  }
  const token = withToken && config.canMintTokens ? await client.mintToken({ sub: "local-dev" }) : undefined;

  let file = args.file;
  if (!file) {
    const folder = vscode.workspace.workspaceFolders?.[0]?.uri;
    const name = `${api.name}${target.kind === "operation" ? `-${target.op.id}` : ""}`.replace(/[^A-Za-z0-9._-]+/g, "-") + ".http";
    const uri = await vscode.window.showSaveDialog({
      title: `Export ${label} as a .http file`,
      defaultUri: folder ? vscode.Uri.joinPath(folder, name) : undefined,
      filters: { "HTTP requests": ["http", "rest"] },
    });
    if (!uri) return undefined;
    file = uri.fsPath;
  }
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, operationsToHttpFile(api, operations, { baseUrl, key, token, params }));
  await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(file), { preview: false });
  return file;
}
