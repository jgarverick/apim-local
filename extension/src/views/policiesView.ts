import * as vscode from "vscode";
import { nameByContent } from "./a11y";
import { GatewayController } from "../controller";
import { PolicyToggleUpdates } from "../core/toggleUpdates";

/**
 * Every policy statement name in the configuration, with a checkbox to turn it off at run time: the
 * same run-time toggles as the control surface's Controls. Policies turned off in apim-local.yaml show
 * as off and can't be turned on here.
 */
export class PoliciesView implements vscode.TreeDataProvider<string>, vscode.Disposable {
  private readonly changed = new vscode.EventEmitter<string | undefined>();
  readonly onDidChangeTreeData = this.changed.event;
  private readonly subscriptions: vscode.Disposable[] = [];
  private disabled = new Set<string>();
  private view?: vscode.TreeView<string>;
  private readonly toggleUpdates = new PolicyToggleUpdates();

  constructor(private readonly controller: GatewayController) {
    this.subscriptions.push(controller.onDidChangeConfig(() => void this.refresh()));
  }

  /** Connects the tree view, for checkbox changes and refreshing when it becomes visible. */
  attach(view: vscode.TreeView<string>): void {
    this.view = view;
    this.subscriptions.push(
      view.onDidChangeCheckboxState(e => void this.onChecked(e)),
      // The control surface can change toggles too, so refresh when the view comes into sight.
      view.onDidChangeVisibility(e => { if (e.visible) void this.refresh(); }),
    );
  }

  /** Reads the run-time toggles from the gateway and redraws. */
  async refresh(): Promise<void> {
    const client = this.controller.gateway;
    this.disabled = new Set(client ? await this.toggleUpdates.read(client).catch(() => []) : []);
    if (this.view) this.view.description = this.disabled.size ? `${this.disabled.size} off` : undefined;
    this.changed.fire(undefined);
  }

  getChildren(element?: string): string[] {
    if (element) return [];
    return [...(this.controller.config?.policyNames ?? [])].sort();
  }

  getTreeItem(name: string): vscode.TreeItem {
    const inSettings = this.controller.config?.disabledInSettings?.includes(name) ?? false;
    const off = inSettings || this.disabled.has(name);
    const item = new vscode.TreeItem(name);
    item.id = `policy:${name}`;
    item.checkboxState = {
      state: off ? vscode.TreeItemCheckboxState.Unchecked : vscode.TreeItemCheckboxState.Checked,
      tooltip: off ? `Turn ${name} on` : `Turn ${name} off`,
      accessibilityInformation: { label: `${name} ${off ? "off" : "on"}` },
    };
    item.description = inSettings ? "off in apim-local.yaml" : this.disabled.has(name) ? "off until restart" : undefined;
    item.contextValue = inSettings ? "policy-settings" : "policy";
    item.tooltip = inSettings
      ? `${name} is turned off in apim-local.yaml (disabledPolicies).`
      : `Clear the checkbox to skip every ${name} statement until the gateway restarts, the same as the control surface's Controls.`;
    return nameByContent(item);
  }

  private async onChecked(e: vscode.TreeCheckboxChangeEvent<string>): Promise<void> {
    const client = this.controller.gateway;
    if (!client) return;
    const inSettings = new Set(this.controller.config?.disabledInSettings ?? []);
    const changes: [string, boolean][] = [];
    for (const [name, state] of e.items) {
      if (inSettings.has(name)) {
        void vscode.window.showInformationMessage(`${name} is turned off in apim-local.yaml. Remove it from disabledPolicies to turn it on.`);
        continue;
      }
      changes.push([name, state === vscode.TreeItemCheckboxState.Checked]);
    }
    try {
      this.disabled = new Set(await this.toggleUpdates.update(client, changes));
    } catch (err) {
      void vscode.window.showErrorMessage(`Couldn't change the policy toggles: ${err instanceof Error ? err.message : String(err)}`);
    }
    if (this.view) this.view.description = this.disabled.size ? `${this.disabled.size} off` : undefined;
    this.changed.fire(undefined);
  }

  /** The policies turned off at run time, for tests. */
  get runtimeDisabled(): string[] {
    return [...this.disabled];
  }

  dispose(): void {
    this.subscriptions.forEach(d => d.dispose());
    this.changed.dispose();
  }
}
