import * as vscode from "vscode";
import { GatewayController, GatewayState, modeLabel, stateLabel } from "../controller";

/** One status bar item with the gateway's state, mode, and port, and the configuration's error count. */
export class StatusBar implements vscode.Disposable {
  private readonly item: vscode.StatusBarItem;
  private readonly subscription: vscode.Disposable;

  constructor(private readonly controller: GatewayController) {
    this.item = vscode.window.createStatusBarItem("apimLocal.status", vscode.StatusBarAlignment.Left, 50);
    this.item.name = "APIM Local";
    this.item.command = "apimLocal.showActions";
    this.render(controller.current);
    this.subscription = vscode.Disposable.from(
      controller.onDidChangeState(s => this.render(s)),
      controller.aspireGateways.onDidChange(() => this.render(controller.current)));
    this.item.show();
  }

  render(s: GatewayState): void {
    const mode = stateLabel(s);
    this.item.backgroundColor = undefined;
    const tip = new vscode.MarkdownString(undefined, true);
    tip.isTrusted = false;

    switch (s.status) {
      case "stopped": {
        const aspire = this.controller.aspireGateways.current;
        if (aspire.length) {
          this.item.text = "$(plug) APIM Local: Attach to Aspire";
          tip.appendMarkdown(`**APIM Local** · Aspire is running ${aspire.map(g => escape(g.name)).join(", ")}\n\nSelect to attach to it or see other actions.`);
          break;
        }
        this.item.text = "$(server) APIM Local";
        tip.appendMarkdown(`**APIM Local** · stopped\n\nMode: ${mode}. Select to start the gateway or see other actions.`);
        break;
      }
      case "starting":
        this.item.text = `$(loading~spin) APIM Local: starting · ${mode}`;
        tip.appendMarkdown(`**APIM Local** · starting in ${mode.toLowerCase()} mode`);
        break;
      case "stopping":
        this.item.text = `$(loading~spin) APIM Local: stopping`;
        tip.appendMarkdown("**APIM Local** · stopping");
        break;
      case "running": {
        const errors = s.errorCount > 0 ? `  $(error) ${s.errorCount}` : "";
        const live = s.live ? "" : " $(debug-disconnect)";
        this.item.text = `$(server-process) APIM Local: running · ${mode}${s.port ? ` · :${s.port}` : ""}${errors}${live}`;
        if (s.errorCount > 0) this.item.backgroundColor = new vscode.ThemeColor("statusBarItem.errorBackground");
        tip.appendMarkdown(`**APIM Local** · running at ${s.baseUrl}\n\n`);
        if (s.info) tip.appendMarkdown(`apim-local ${s.info.version.split("+")[0]} · ${s.description ?? ""}\n\n`);
        if (s.errorCount > 0) tip.appendMarkdown(`$(error) The configuration has ${s.errorCount} error${s.errorCount === 1 ? "" : "s"}. See the output or the control surface.\n\n`);
        if (!s.live) tip.appendMarkdown("$(debug-disconnect) Reconnecting to the gateway's event stream.\n\n");
        tip.appendMarkdown("Select for actions.");
        break;
      }
      case "error":
        this.item.text = "$(error) APIM Local: stopped";
        this.item.backgroundColor = new vscode.ThemeColor("statusBarItem.warningBackground");
        tip.appendMarkdown(`**APIM Local** · stopped with an error\n\n${escape(s.message ?? "")}\n\nSelect for actions.`);
        break;
    }
    this.item.tooltip = tip;
    this.item.accessibilityInformation = { label: this.item.text.replace(/\$\([^)]+\)\s*/g, "") };
  }

  dispose(): void {
    this.subscription.dispose();
    this.item.dispose();
  }
}

interface ActionItem extends vscode.QuickPickItem {
  command: string;
}

/** The quick pick the status bar item opens, with the actions that make sense in the current state. */
export async function showActions(controller: GatewayController): Promise<void> {
  const s = controller.current;
  const running = s.status === "running";
  const items: ActionItem[] = [];
  if (!running && !controller.busy) {
    const aspire = controller.aspireGateways.current;
    if (aspire.length) items.push({ label: "$(plug) Attach to Aspire", description: aspire.map(g => g.name).join(", "), command: "apimLocal.attachAspire" });
    items.push({ label: "$(play) Start", description: modeLabel(controller.readSettings()?.mode ?? "local"), command: "apimLocal.start" });
    items.push({ label: "$(plug) Attach to a running gateway", command: "apimLocal.attach" });
  }
  if (running) {
    items.push({ label: "$(debug-stop) Stop", description: s.mode === "attach" ? "Disconnect" : undefined, command: "apimLocal.stop" });
    items.push({ label: "$(debug-restart) Restart", command: "apimLocal.restart" });
    items.push({ label: "$(refresh) Reload configuration", command: "apimLocal.reload" });
    items.push({ label: "$(dashboard) Open control surface", description: s.baseUrl, command: "apimLocal.openControlSurface" });
  }
  items.push({ label: "$(output) Show output", command: "apimLocal.showOutput" });

  const pick = await vscode.window.showQuickPick(items, { title: `APIM Local · ${s.status}`, placeHolder: "Choose an action" });
  if (pick) await vscode.commands.executeCommand(pick.command);
}

function escape(text: string): string {
  return text.replace(/[\\`*_{}[\]()#+\-.!|<>]/g, "\\$&");
}
