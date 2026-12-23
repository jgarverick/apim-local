import * as fs from "fs";
import * as vscode from "vscode";
import { GatewayController } from "./controller";
import { operationPolicyCandidates } from "./core/operations";
import { RequestDetail, RequestSummary, toCurl, toHttpFile } from "./core/requests";
import { resolveArtifactPath, samePath } from "./core/sources";
import { ExportHttpArgs, exportHttpFile } from "./commands/export";
import { SendRequestArgs, mintToken, sendRequest } from "./commands/send";
import { GatewayDebugger } from "./debug/debugger";
import { EffectivePolicyProvider, POLICY_SCHEME, effectivePolicyUri } from "./editors/effectivePolicy";
import { POLICY_LENS_SELECTOR, PolicyLensProvider } from "./editors/policyLens";
import { RequestDetailPanel, replay } from "./editors/requestDetail";
import { Problems } from "./problems";
import { ControlSurfacePanel } from "./ui/controlSurface";
import { StatusBar, showActions } from "./ui/statusBar";
import { ApisNode, ApisView } from "./views/apisView";
import { GatewayNode, GatewayView } from "./views/gatewayView";
import { openFileAt, localPath } from "./views/open";
import { PoliciesView } from "./views/policiesView";
import { RequestsView } from "./views/requestsView";

/** What the extension returns from activate, for integration tests and other extensions. */
export interface ApimLocalApi {
  controller: GatewayController;
  views: { gateway: GatewayView; apis: ApisView; requests: RequestsView; policies: PoliciesView };
  effectivePolicies: EffectivePolicyProvider;
  problems: Problems;
  debugger: GatewayDebugger;
}

let controller: GatewayController | undefined;

export function activate(context: vscode.ExtensionContext): ApimLocalApi {
  const output = vscode.window.createOutputChannel("APIM Local");
  controller = new GatewayController(context, output);
  const c = controller;

  const gatewayView = new GatewayView(c);
  const apisView = new ApisView(c);
  const requestsView = new RequestsView(c);
  const policiesView = new PoliciesView(c);
  const requestsTree = vscode.window.createTreeView("apimLocal.requests", { treeDataProvider: requestsView });
  const policiesTree = vscode.window.createTreeView("apimLocal.policies", { treeDataProvider: policiesView, manageCheckboxStateManually: true });
  requestsView.attach(requestsTree);
  policiesView.attach(policiesTree);
  const effectivePolicies = new EffectivePolicyProvider(c);
  const problems = new Problems(c);
  const gatewayDebugger = new GatewayDebugger(c, context.globalStorageUri);
  const policyLenses = new PolicyLensProvider(c);

  /** The operation from a tree item or command argument, with a picker as the fallback. */
  const operationFrom = async (node?: ApisNode): Promise<ApisNode | undefined> => {
    if (node && node.kind !== "api") return node;
    const apis = c.config?.apis ?? [];
    const pick = await vscode.window.showQuickPick(apis.flatMap(api => api.operations.map(op => ({
      label: `${op.method} ${op.urlTemplate}`, description: `${api.displayName}${api.isCurrent ? "" : ` · rev ${api.revision}`}`, detail: op.name, node: { kind: "operation" as const, api, op },
    }))), { placeHolder: "Choose an operation", matchOnDescription: true });
    return pick?.node;
  };

  const policyFileFor = (node: ApisNode): string | undefined => {
    if (node.kind === "api" || !c.artifactsRoot) return undefined;
    return operationPolicyCandidates(node.api, node.op).map(rel => resolveArtifactPath(rel, c.artifactsRoot!)).find(f => fs.existsSync(f));
  };

  context.subscriptions.push(
    output,
    new StatusBar(c),
    gatewayView, apisView, requestsView, policiesView, requestsTree, policiesTree, effectivePolicies, problems, gatewayDebugger,
    vscode.window.registerTreeDataProvider("apimLocal.gateway", gatewayView),
    vscode.window.registerTreeDataProvider("apimLocal.apis", apisView),
    vscode.workspace.registerTextDocumentContentProvider(POLICY_SCHEME, effectivePolicies),
    vscode.languages.registerDefinitionProvider({ scheme: POLICY_SCHEME }, effectivePolicies),
    policyLenses,
    vscode.languages.registerCodeLensProvider(POLICY_LENS_SELECTOR, policyLenses),

    vscode.commands.registerCommand("apimLocal.start", () => c.start()),
    vscode.commands.registerCommand("apimLocal.stop", () => c.stop()),
    vscode.commands.registerCommand("apimLocal.restart", () => c.restart()),
    vscode.commands.registerCommand("apimLocal.attach", (url?: string) => c.attach(typeof url === "string" ? url : undefined)),
    vscode.commands.registerCommand("apimLocal.attachAspire", () => c.attachAspire()),
    vscode.commands.registerCommand("apimLocal.reload", () => c.reload()),
    vscode.commands.registerCommand("apimLocal.debug", () => gatewayDebugger.debug()),
    vscode.commands.registerCommand("apimLocal.openControlSurface", async () => {
      if (c.current.status !== "running") {
        const choice = await vscode.window.showInformationMessage("The gateway isn't running. Start it?", "Start");
        if (choice !== "Start") return;
        await c.start();
        if (!c.gateway) return;
      }
      await ControlSurfacePanel.show(c, context.extensionUri);
    }),
    vscode.commands.registerCommand("apimLocal.showOutput", () => output.show(true)),
    vscode.commands.registerCommand("apimLocal.showActions", () => showActions(c)),
    vscode.commands.registerCommand("apimLocal.clearManagementKey", () => c.forgetAttachKey()),

    // APIs
    vscode.commands.registerCommand("apimLocal.openEffectivePolicy", async (node?: ApisNode) => {
      const target = await operationFrom(node);
      if (!target || target.kind === "api") return;
      const uri = effectivePolicyUri(target.api.id, target.op.id, target.kind === "product" ? target.product : undefined);
      const doc = await vscode.workspace.openTextDocument(uri);
      await vscode.window.showTextDocument(doc, { preview: true });
    }),
    vscode.commands.registerCommand("apimLocal.openPolicyFile", async (node?: ApisNode) => {
      const target = await operationFrom(node);
      if (!target || target.kind === "api") return;
      const file = policyFileFor(target);
      if (file) return openFileAt(file, undefined, { preview: false });
      void vscode.window.showInformationMessage(`${target.op.method} ${target.op.urlTemplate} has no policy file of its own. Its effective policy comes from the API, product, and global policies.`);
    }),
    vscode.commands.registerCommand("apimLocal.openGeneratedCode", async (node?: ApisNode) => {
      const target = await operationFrom(node);
      const client = c.gateway;
      if (!target || target.kind === "api" || !client) return;
      const file = policyFileFor(target);
      const expressions = await client.expressions().catch(() => []);
      const match = file ? expressions.find(e => e.path && samePath(localPath(c, e.path), file)) ?? expressions.find(e => samePath(resolveArtifactPath(e.file, c.artifactsRoot ?? ""), file)) : undefined;
      if (!match) {
        void vscode.window.showInformationMessage(`${target.op.method} ${target.op.urlTemplate} has no policy expressions of its own, so there's no generated code for it.`);
        return;
      }
      await openFileAt(localPath(c, match.generatedFile), match.generatedLine, { preview: false });
    }),
    vscode.commands.registerCommand("apimLocal.sendRequest", (arg?: ApisNode | SendRequestArgs) => {
      const args: SendRequestArgs = arg && "kind" in arg ? (arg.kind === "api" ? {} : { api: arg.api, op: arg.op }) : arg ?? {};
      return sendRequest(c, context.workspaceState, args);
    }),
    vscode.commands.registerCommand("apimLocal.mintToken", () => mintToken(c, context.workspaceState)),
    vscode.commands.registerCommand("apimLocal.exportHttpFile", (arg?: ApisNode | ExportHttpArgs) => {
      if (arg && "kind" in arg) {
        if (arg.kind === "product") return exportHttpFile(c, context.workspaceState, { kind: "operation", api: arg.api, op: arg.op });
        return exportHttpFile(c, context.workspaceState, arg.kind === "api" ? { kind: "api", api: arg.api } : { kind: "operation", api: arg.api, op: arg.op });
      }
      return exportHttpFile(c, context.workspaceState, undefined, arg ?? {});
    }),
    vscode.commands.registerCommand("apimLocal.resetRateLimits", async () => {
      await c.gateway?.resetRateLimits();
      vscode.window.setStatusBarMessage("$(check) APIM Local: rate-limit counters reset", 3000);
    }),
    vscode.commands.registerCommand("apimLocal.copyKey", async (node?: GatewayNode) => {
      if (node?.kind !== "subscription" || !node.subscription.key) return;
      await vscode.env.clipboard.writeText(node.subscription.key);
      vscode.window.setStatusBarMessage(`$(copy) Copied the key for ${node.subscription.displayName || node.subscription.name}`, 3000);
    }),

    // Requests
    vscode.commands.registerCommand("apimLocal.openRequest", (r?: RequestSummary | string) => {
      const id = typeof r === "string" ? r : r?.id;
      return id ? RequestDetailPanel.show(c, id) : undefined;
    }),
    vscode.commands.registerCommand("apimLocal.replayRequest", async (r?: RequestSummary | RequestDetail) => {
      if (!r || !c.gateway) return undefined;
      const detail = "clientRequest" in r ? r : await c.gateway.requestDetail(r.id);
      return replay(c, detail);
    }),
    vscode.commands.registerCommand("apimLocal.copyRequestAsCurl", async (r?: RequestSummary) => {
      if (!r || !c.gateway || !c.current.baseUrl) return;
      const d = await c.gateway.requestDetail(r.id);
      if (d.clientRequest) await vscode.env.clipboard.writeText(toCurl(d.clientRequest, c.current.baseUrl));
      vscode.window.setStatusBarMessage("$(copy) Copied the request as curl", 3000);
    }),
    vscode.commands.registerCommand("apimLocal.copyRequestAsHttp", async (r?: RequestSummary) => {
      if (!r || !c.gateway || !c.current.baseUrl) return;
      const d = await c.gateway.requestDetail(r.id);
      if (d.clientRequest) await vscode.env.clipboard.writeText(toHttpFile(d.clientRequest, c.current.baseUrl));
      vscode.window.setStatusBarMessage("$(copy) Copied the request as a .http request", 3000);
    }),
    vscode.commands.registerCommand("apimLocal.filterRequests", async () => {
      const text = await vscode.window.showInputBox({
        title: "Filter requests",
        prompt: "Words to match in the method, path, API, operation, subscription, or status. Use 2xx, 4xx, or 5xx for a status class.",
        value: requestsView.filter,
      });
      if (text !== undefined) requestsView.setFilter(text);
    }),
    vscode.commands.registerCommand("apimLocal.clearRequestFilter", () => requestsView.setFilter("")),
    vscode.commands.registerCommand("apimLocal.clearRequests", async () => {
      await c.gateway?.clearRequests();
    }),

    vscode.workspace.onDidChangeConfiguration(e => {
      if (e.affectsConfiguration("apimLocal") && c.current.status === "running" && c.current.mode !== "attach") {
        void vscode.window.showInformationMessage("APIM Local settings changed. Restart the gateway to use them.", "Restart").then(choice => {
          if (choice === "Restart") void c.restart();
        });
      }
    }),
  );

  if (c.readSettings()?.autoStart && vscode.workspace.isTrusted) void c.start();
  return { controller: c, views: { gateway: gatewayView, apis: apisView, requests: requestsView, policies: policiesView }, effectivePolicies, problems, debugger: gatewayDebugger };
}

export async function deactivate(): Promise<void> {
  // Stop a gateway the extension started, so no process or container outlives the window.
  await controller?.dispose();
  controller = undefined;
}
