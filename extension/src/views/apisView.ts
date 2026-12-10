import * as vscode from "vscode";
import { nameByContent } from "./a11y";
import { GatewayController } from "../controller";
import { ApiInfo, OperationInfo, operationLabel } from "../core/operations";

export type ApisNode =
  | { kind: "api"; api: ApiInfo }
  | { kind: "operation"; api: ApiInfo; op: OperationInfo }
  | { kind: "product"; api: ApiInfo; op: OperationInfo; product: string };

/** APIs, with revision and version, then operations as `GET /orders/{orderId}`, then their products. */
export class ApisView implements vscode.TreeDataProvider<ApisNode>, vscode.Disposable {
  private readonly changed = new vscode.EventEmitter<ApisNode | undefined>();
  readonly onDidChangeTreeData = this.changed.event;
  private readonly subscription: vscode.Disposable;

  constructor(private readonly controller: GatewayController) {
    this.subscription = controller.onDidChangeConfig(() => this.changed.fire(undefined));
  }

  getChildren(node?: ApisNode): ApisNode[] {
    const apis = this.controller.config?.apis ?? [];
    if (!node) {
      return [...apis]
        .sort((a, b) => a.displayName.localeCompare(b.displayName) || Number(b.isCurrent) - Number(a.isCurrent) || (a.revision ?? "").localeCompare(b.revision ?? ""))
        .map(api => ({ kind: "api" as const, api }));
    }
    if (node.kind === "api") return node.api.operations.map(op => ({ kind: "operation" as const, api: node.api, op }));
    if (node.kind === "operation") return node.api.products.map(product => ({ kind: "product" as const, api: node.api, op: node.op, product }));
    return [];
  }

  getTreeItem(node: ApisNode): vscode.TreeItem {
    switch (node.kind) {
      case "api": {
        const { api } = node;
        const item = new vscode.TreeItem(api.displayName || api.name, vscode.TreeItemCollapsibleState.Expanded);
        const details = [api.route || "/"];
        if (api.revision && (!api.isCurrent || api.revision !== "1")) details.push(`rev ${api.revision}${api.isCurrent ? " (current)" : ""}`);
        if (api.version) details.push(`${api.version} (${api.versioningScheme?.toLowerCase()})`);
        item.description = details.join(" · ");
        item.iconPath = new vscode.ThemeIcon(api.isCurrent ? "symbol-namespace" : "history");
        item.contextValue = "api";
        item.id = `api:${api.id}`;
        item.tooltip = new vscode.MarkdownString(`**${api.displayName}** (\`${api.id}\`)\n\n${details.join(" · ")}\n\nProducts: ${api.products.join(", ") || "none"}`);
        return nameByContent(item);
      }
      case "operation": {
        const { api, op } = node;
        const item = new vscode.TreeItem(operationLabel(op), api.products.length ? vscode.TreeItemCollapsibleState.Collapsed : vscode.TreeItemCollapsibleState.None);
        item.description = op.name;
        item.iconPath = new vscode.ThemeIcon("symbol-method");
        item.contextValue = "operation";
        item.id = `op:${api.id}/${op.id}`;
        item.tooltip = `${op.name} (${op.id})\nSelect to open the effective policy.`;
        item.command = { command: "apimLocal.openEffectivePolicy", title: "Open Effective Policy", arguments: [node] };
        return nameByContent(item);
      }
      case "product": {
        const item = new vscode.TreeItem(node.product, vscode.TreeItemCollapsibleState.None);
        item.description = "effective policy with this product";
        item.iconPath = new vscode.ThemeIcon("package");
        item.contextValue = "product";
        item.id = `product:${node.api.id}/${node.op.id}/${node.product}`;
        item.command = { command: "apimLocal.openEffectivePolicy", title: "Open Effective Policy", arguments: [node] };
        return nameByContent(item);
      }
    }
  }

  dispose(): void {
    this.subscription.dispose();
    this.changed.dispose();
  }
}
