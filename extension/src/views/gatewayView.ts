import * as vscode from "vscode";
import { nameByContent } from "./a11y";
import { GatewayController, modeLabel } from "../controller";
import { SubscriptionInfo } from "../core/operations";
import { localPath } from "./open";

export type GatewayNode =
  | { kind: "status" }
  | { kind: "sources" }
  | { kind: "source"; label: string; path: string; folder: boolean }
  | { kind: "generation" }
  | { kind: "subscriptions" }
  | { kind: "subscription"; subscription: SubscriptionInfo };

/** The running gateway: mode and URL, sources, expression generation, and subscriptions with their keys. */
export class GatewayView implements vscode.TreeDataProvider<GatewayNode>, vscode.Disposable {
  private readonly changed = new vscode.EventEmitter<GatewayNode | undefined>();
  readonly onDidChangeTreeData = this.changed.event;
  private readonly subscriptions: vscode.Disposable[];
  private pending?: NodeJS.Timeout;
  private shown: unknown[] = [];

  constructor(private readonly controller: GatewayController) {
    this.subscriptions = [
      controller.onDidChangeConfig(() => this.refresh()),
      controller.onDidChangeState(() => this.refresh()),
    ];
  }

  /**
   * Redraws once for changes that arrive together, and only when they change something this view shows. A redraw replaces
   * every item, and VS Code drops a click on an item that was just replaced.
   */
  private refresh(): void {
    this.pending ??= setTimeout(() => {
      this.pending = undefined;
      const s = this.controller.current;
      // The view shows everything about a running gateway except whether its event stream is connected.
      const shown = s.status === "running" ? [...Object.values({ ...s, live: undefined }), this.controller.config] : [];
      if (shown.length === this.shown.length && shown.every((value, i) => value === this.shown[i])) return;
      this.shown = shown;
      this.changed.fire(undefined);
    }, 0);
  }

  getChildren(node?: GatewayNode): GatewayNode[] {
    const s = this.controller.current;
    // No items while stopped, so the view shows its welcome content with a Start button.
    if (s.status !== "running") return [];
    if (!node) return [{ kind: "status" }, { kind: "sources" }, { kind: "generation" }, { kind: "subscriptions" }];
    if (node.kind === "sources") {
      const p = s.info?.paths;
      const items: GatewayNode[] = [];
      if (p?.artifacts) items.push({ kind: "source", label: "Artifacts", path: this.controller.artifactsRoot ?? p.artifacts, folder: true });
      if (p?.localSettings) items.push({ kind: "source", label: "Local settings", path: localPath(this.controller, p.localSettings), folder: false });
      if (p?.overrides) items.push({ kind: "source", label: "Overrides", path: localPath(this.controller, p.overrides), folder: false });
      if (p?.generated) items.push({ kind: "source", label: "Generated code", path: this.controller.generatedRoot ?? p.generated, folder: true });
      return items;
    }
    if (node.kind === "subscriptions") return (this.controller.config?.subscriptions ?? []).map(subscription => ({ kind: "subscription" as const, subscription }));
    return [];
  }

  getTreeItem(node: GatewayNode): vscode.TreeItem {
    const s = this.controller.current;
    switch (node.kind) {
      case "status": {
        const item = new vscode.TreeItem(`Running · ${modeLabel(s.mode)}`);
        item.description = s.baseUrl;
        item.iconPath = new vscode.ThemeIcon(s.errorCount ? "error" : "pass-filled", new vscode.ThemeColor(s.errorCount ? "errorForeground" : "testing.iconPassed"));
        item.tooltip = `apim-local ${s.info?.version.split("+")[0] ?? ""} · ${s.description ?? ""}\nSelect to open the control surface.`;
        item.command = { command: "apimLocal.openControlSurface", title: "Open Control Surface" };
        item.contextValue = "status";
        return nameByContent(item);
      }
      case "sources": {
        const item = new vscode.TreeItem("Sources", vscode.TreeItemCollapsibleState.Collapsed);
        item.iconPath = new vscode.ThemeIcon("files");
        return nameByContent(item);
      }
      case "source": {
        const item = new vscode.TreeItem(node.label);
        item.description = node.path;
        item.tooltip = node.path;
        item.resourceUri = vscode.Uri.file(node.path);
        item.iconPath = new vscode.ThemeIcon(node.folder ? "folder" : "file");
        item.command = node.folder
          ? { command: "revealInExplorer", title: "Reveal in Explorer", arguments: [vscode.Uri.file(node.path)] }
          : { command: "vscode.open", title: "Open", arguments: [vscode.Uri.file(node.path)] };
        return nameByContent(item);
      }
      case "generation": {
        const c = this.controller.config;
        const errors = s.errorCount;
        const item = new vscode.TreeItem(`Expression generation ${c?.expressionGeneration ?? "-"}`);
        item.description = `${c?.expressions ?? 0} expressions${errors ? ` · ${errors} error${errors === 1 ? "" : "s"}` : ""}`;
        item.iconPath = new vscode.ThemeIcon("symbol-event");
        item.tooltip = c?.loadedAt ? `Loaded at ${new Date(c.loadedAt).toLocaleTimeString()}` : undefined;
        return nameByContent(item);
      }
      case "subscriptions": {
        const item = new vscode.TreeItem("Subscriptions", vscode.TreeItemCollapsibleState.Expanded);
        item.iconPath = new vscode.ThemeIcon("key");
        return nameByContent(item);
      }
      case "subscription": {
        const sub = node.subscription;
        const item = new vscode.TreeItem(sub.displayName || sub.name);
        item.description = `${sub.key ?? "no key"} · ${sub.scope}${sub.state === "active" ? "" : ` · ${sub.state}`}`;
        item.iconPath = new vscode.ThemeIcon(sub.state === "active" ? "key" : "circle-slash");
        item.contextValue = sub.key ? "subscription" : "subscription-nokey";
        item.tooltip = `${sub.name}\nScope: ${sub.scope}\nPrimary key: ${sub.key ?? "none"}${sub.secondaryKey ? `\nSecondary key: ${sub.secondaryKey}` : ""}`;
        return nameByContent(item);
      }
    }
  }

  dispose(): void {
    clearTimeout(this.pending);
    this.subscriptions.forEach(d => d.dispose());
    this.changed.dispose();
  }
}
