import * as vscode from "vscode";
import { nameByContent } from "./a11y";
import { GatewayController } from "../controller";
import { RequestSummary, matchesFilter } from "../core/requests";

/** The live request feed, newest first, with a text and status filter. */
export class RequestsView implements vscode.TreeDataProvider<RequestSummary>, vscode.Disposable {
  private readonly changed = new vscode.EventEmitter<RequestSummary | undefined>();
  readonly onDidChangeTreeData = this.changed.event;
  private readonly subscription: vscode.Disposable;
  private view?: vscode.TreeView<RequestSummary>;
  private filterText = "";

  constructor(private readonly controller: GatewayController) {
    this.subscription = controller.onDidChangeRequests(() => this.update());
  }

  attach(view: vscode.TreeView<RequestSummary>): void {
    this.view = view;
    this.update();
  }

  get filter(): string {
    return this.filterText;
  }

  setFilter(text: string): void {
    this.filterText = text.trim();
    void vscode.commands.executeCommand("setContext", "apimLocal.requestsFiltered", this.filterText.length > 0);
    this.update();
  }

  private update(): void {
    if (this.view) {
      const shown = this.visible().length;
      const total = this.controller.requests.length;
      this.view.description = this.filterText ? `${this.filterText} · ${shown} of ${total}` : total ? `${total}` : undefined;
      this.view.message = this.filterText && total && !shown ? "No requests match the filter." : undefined;
    }
    this.changed.fire(undefined);
  }

  /** The requests the view shows, after the filter. */
  visible(): RequestSummary[] {
    return this.filterText ? this.controller.requests.filter(r => matchesFilter(r, this.filterText)) : this.controller.requests;
  }

  getChildren(element?: RequestSummary): RequestSummary[] {
    return element ? [] : this.visible();
  }

  getTreeItem(r: RequestSummary): vscode.TreeItem {
    const item = new vscode.TreeItem(`${r.status} ${r.method} ${r.path}${r.query ?? ""}`);
    item.id = `request:${r.id}`;
    const time = new Date(r.timestamp).toLocaleTimeString();
    const where = [r.apiId, r.operationId].filter(Boolean).join(" · ") || "no matching operation";
    item.description = `${where} · ${Math.round(r.elapsedMs)} ms · ${time}`;
    item.iconPath = r.status >= 500
      ? new vscode.ThemeIcon("error", new vscode.ThemeColor("errorForeground"))
      : r.status >= 400
        ? new vscode.ThemeIcon("warning", new vscode.ThemeColor("editorWarning.foreground"))
        : new vscode.ThemeIcon("pass", new vscode.ThemeColor("testing.iconPassed"));
    item.tooltip = new vscode.MarkdownString([
      `**${r.status} ${r.method}** \`${r.path}${r.query ?? ""}\``,
      `API: ${r.apiId ?? "none"} · operation: ${r.operationId ?? "none"}${r.productId ? ` · product: ${r.productId}` : ""}`,
      `Subscription: ${r.subscription ?? "none"} · ${r.elapsedMs.toFixed(1)} ms · ${r.policyCount ?? 0} policies`,
      r.errorReason ? `Error: ${r.errorReason}` : "",
      time,
    ].filter(Boolean).join("\n\n"));
    item.contextValue = "request";
    item.command = { command: "apimLocal.openRequest", title: "Open Request", arguments: [r] };
    return nameByContent(item);
  }

  dispose(): void {
    this.subscription.dispose();
    this.changed.dispose();
  }
}
