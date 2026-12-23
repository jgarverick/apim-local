import * as vscode from "vscode";
import { ASPIRE_FILE_GLOB, AspireGateway, readAspireFile, sameGateway } from "./core/aspire";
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
  private readonly revisions = new Map<string, number>();
  private readonly initialDiscovery: Promise<void>;
  private pendingRefresh?: Promise<void>;
  private generation = 0;
  private disposed = false;

  constructor() {
    const watcher = vscode.workspace.createFileSystemWatcher(ASPIRE_FILE_GLOB);
    const update = (uri: vscode.Uri) => {
      this.revisions.set(uri.fsPath, (this.revisions.get(uri.fsPath) ?? 0) + 1);
      this.files.set(uri.fsPath, readAspireFile(uri.fsPath));
      void this.refresh();
    };
    this.subscriptions.push(watcher, watcher.onDidCreate(update), watcher.onDidChange(update), watcher.onDidDelete(uri => {
      this.revisions.set(uri.fsPath, (this.revisions.get(uri.fsPath) ?? 0) + 1);
      this.files.delete(uri.fsPath);
      void this.refresh();
    }));
    // Search with no exclusions: null also turns off files.exclude, where some people hide .apim-local.
    this.initialDiscovery = (async () => {
      try {
        const uris = await vscode.workspace.findFiles(ASPIRE_FILE_GLOB, null);
        if (this.disposed) return;
        for (const uri of uris) {
          if (!this.revisions.has(uri.fsPath)) this.files.set(uri.fsPath, readAspireFile(uri.fsPath));
        }
        await this.refresh();
      } catch {
        // Discovery can fail when the workspace is closing.
      }
    })();
  }

  /** Waits until the initial workspace search has completed. */
  async ready(): Promise<void> {
    await this.initialDiscovery;
  }

  /** Keeps the gateways that answer, because an AppHost that crashed leaves its file behind. */
  refresh(): Promise<void> {
    const generation = ++this.generation;
    this.listed = [...this.files.values()].flat();
    const listed = this.listed;
    const pending = (async () => {
      const answers = await Promise.all(listed.map(async g => {
        const found = await probe(g.url, g.managementKey, 1500, true);
        return found.kind === "gateway" ? g : undefined;
      }));
      if (this.disposed) return;
      if (generation !== this.generation) return this.pendingRefresh;
      this.current = answers.filter(g => g !== undefined);
      void vscode.commands.executeCommand("setContext", "apimLocal.aspireAvailable", this.current.length > 0);
      this.changed.fire();
    })();
    this.pendingRefresh = pending;
    return pending;
  }

  /** The gateway to attach to: the only one, or the one you pick. */
  async pick(gateways?: AspireGateway[]): Promise<AspireGateway | undefined> {
    await this.ready();
    await this.refresh();
    const available = gateways ? this.current.filter(g => gateways.some(candidate => sameGateway(g, candidate))) : this.current;
    if (available.length <= 1) return available[0];
    const pick = await vscode.window.showQuickPick(
      available.map(gateway => ({ label: gateway.name, description: gateway.url, detail: gateway.artifactsPath, gateway })),
      { title: "Attach to Aspire", placeHolder: "Choose a gateway" });
    return pick?.gateway;
  }

  dispose(): void {
    this.disposed = true;
    this.subscriptions.forEach(s => s.dispose());
  }
}
