import * as vscode from "vscode";
import { ASPIRE_FILE_GLOB, AspireGateway, readAspireFile } from "./core/aspire";
import { probe } from "./core/detect";

/**
 * Watches the workspace for gateways an Aspire AppHost started. The hosting package writes
 * `.apim-local/aspire.json` while a gateway runs and removes it when the gateway stops.
 */
export class AspireGateways implements vscode.Disposable {
  /** The gateways that answer, across every file in the workspace. */
  current: AspireGateway[] = [];

  /** Every gateway the files list, whether or not it answers. */
  listed: AspireGateway[] = [];

  private readonly files = new Map<string, AspireGateway[]>();
  private readonly changed = new vscode.EventEmitter<void>();
  readonly onDidChange = this.changed.event;
  private readonly subscriptions: vscode.Disposable[] = [this.changed];
  private generation = 0;
  private disposed = false;

  constructor() {
    const watcher = vscode.workspace.createFileSystemWatcher(ASPIRE_FILE_GLOB);
    const update = (uri: vscode.Uri) => {
      this.files.set(uri.fsPath, readAspireFile(uri.fsPath));
      void this.refresh();
    };
    this.subscriptions.push(watcher, watcher.onDidCreate(update), watcher.onDidChange(update), watcher.onDidDelete(uri => {
      this.files.delete(uri.fsPath);
      void this.refresh();
    }));
    // Search with no exclusions: null also turns off files.exclude, where some people hide .apim-local.
    void vscode.workspace.findFiles(ASPIRE_FILE_GLOB, null).then(uris => {
      for (const uri of uris) this.files.set(uri.fsPath, readAspireFile(uri.fsPath));
      if (uris.length) void this.refresh();
    });
  }

  /** Keeps the gateways that answer, because an AppHost that crashed leaves its file behind. */
  private async refresh(): Promise<void> {
    const generation = ++this.generation;
    this.listed = [...this.files.values()].flat();
    const answers = await Promise.all(this.listed.map(async g => {
      const found = await probe(g.url, g.managementKey);
      return found.kind === "gateway" ? g : undefined;
    }));
    if (this.disposed || generation !== this.generation) return;
    this.current = answers.filter(g => g !== undefined);
    void vscode.commands.executeCommand("setContext", "apimLocal.aspireAvailable", this.current.length > 0);
    this.changed.fire();
  }

  /** The gateway to attach to: the only one, or the one you pick. */
  async pick(gateways = this.current): Promise<AspireGateway | undefined> {
    if (gateways.length <= 1) return gateways[0];
    const pick = await vscode.window.showQuickPick(
      gateways.map(gateway => ({ label: gateway.name, description: gateway.url, detail: gateway.artifactsPath, gateway })),
      { title: "Attach to Aspire", placeHolder: "Choose a gateway" });
    return pick?.gateway;
  }

  dispose(): void {
    this.disposed = true;
    this.subscriptions.forEach(s => s.dispose());
  }
}
