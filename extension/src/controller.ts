import * as vscode from "vscode";
import * as fs from "fs";
import { AspireGateways } from "./aspire";
import { AspireGateway, gatewaysOn, sameGateway } from "./core/aspire";
import { GatewayClient, GatewayConfig, GatewayHttpError, GatewayInfo, errorCount } from "./core/client";
import { RequestSummary } from "./core/requests";
import { findArtifactsFolder, resolvePath } from "./core/settings";
import { probe } from "./core/detect";
import { EventStream } from "./core/events";
import { GatewayNotFoundError } from "./core/commands";
import { Mode, RawSettings, ResolvedSettings, SettingsError, resolveSettings } from "./core/settings";
import { checkApiVersion } from "./core/version";
import { AttachRunner } from "./runners/attach";
import { DockerRunner } from "./runners/docker";
import { LocalRunner } from "./runners/local";
import { Connection, ExitInfo, Runner, StartError } from "./runners/runner";

export type Status = "stopped" | "starting" | "running" | "stopping" | "error";

export interface GatewayState {
  status: Status;
  mode: Mode;
  baseUrl?: string;
  port?: number;
  /** Errors in the gateway's loaded configuration. */
  errorCount: number;
  /** True while the event stream is connected. */
  live: boolean;
  info?: GatewayInfo;
  /** The gateway's resource name, when an Aspire AppHost started it. */
  aspire?: string;
  /** Where the gateway came from, such as "the apim-local .NET tool". */
  description?: string;
  /** Why the gateway isn't running, after an error. */
  message?: string;
}

const MODE_LABELS: Record<Mode, string> = { local: "Local", docker: "Docker", attach: "Attached" };
export const modeLabel = (mode: Mode): string => MODE_LABELS[mode];
const ASPIRE_DISCONNECTED_CHECK_MS = 5000;
/** How the current gateway runs, for the status bar and the Gateway view. */
export const stateLabel = (s: GatewayState): string => s.aspire ? "Aspire" : modeLabel(s.mode);

/** Starts, stops, and watches one gateway for the workspace, and publishes its state. */
export class GatewayController implements vscode.Disposable {
  private state: GatewayState;
  private readonly changed = new vscode.EventEmitter<GatewayState>();
  readonly onDidChangeState = this.changed.event;

  private runner?: Runner;
  private client?: GatewayClient;
  private events?: EventStream;
  private lastAttachUrl?: string;
  private settings?: ResolvedSettings;
  /** The attached gateway's entry, when an Aspire AppHost started it. */
  private aspire?: AspireGateway;
  private aspireCheck?: ReturnType<typeof setTimeout>;
  private aspireCheckGeneration = 0;

  /** Gateways that an Aspire AppHost is running on any artifacts in this workspace. */
  readonly aspireGateways = new AspireGateways();

  /** The gateway's configuration, as of the last load or reload. */
  config?: GatewayConfig;
  private readonly configChanged = new vscode.EventEmitter<GatewayConfig | undefined>();
  readonly onDidChangeConfig = this.configChanged.event;

  /** The request log, newest first, kept current from the event stream. */
  requests: RequestSummary[] = [];
  private readonly requestsChanged = new vscode.EventEmitter<void>();
  readonly onDidChangeRequests = this.requestsChanged.event;
  static readonly MAX_REQUESTS = 500;

  /** The running gateway's connection: its URL, key, process, and container. */
  connection?: Connection;

  /** Called before the gateway stops, so a debug session can detach first. */
  beforeStop?: () => Promise<void>;

  /** Where the gateway's artifacts and generated sources are on this machine, for opening files. */
  artifactsRoot?: string;
  generatedRoot?: string;

  constructor(private readonly context: vscode.ExtensionContext, private readonly output: vscode.OutputChannel) {
    this.state = { status: "stopped", mode: this.readSettings()?.mode ?? "local", errorCount: 0, live: false };
    // Aspire owns the gateway's lifetime, so disconnect when Aspire stops or replaces it.
    this.aspireGateways.onDidChange(() => {
      const attached = this.aspire;
      if (attached && this.state.status === "running" && !this.aspireGateways.listed.some(g => sameGateway(g, attached))) {
        this.log(`Aspire stopped ${attached.name}.`);
        void this.stop();
      }
    });
  }

  get current(): GatewayState {
    return this.state;
  }

  /** A client for the running gateway, with its key. */
  get gateway(): GatewayClient | undefined {
    return this.state.status === "running" ? this.client : undefined;
  }

  /** Resolved settings owned by this extension's current local or Docker gateway. */
  get resolvedSettings(): Readonly<ResolvedSettings> | undefined {
    return this.settings;
  }

  /** Where a container's settings files are on this machine, when the extension or Aspire mounted them. */
  get containerSettings(): { localSettings?: string; overrides?: string } | undefined {
    if (this.aspire?.mode === "container") return { localSettings: this.aspire.settingsPath, overrides: this.aspire.overridesPath };
    return this.settings?.mode === "docker" ? { localSettings: this.settings.localSettingsPath, overrides: this.settings.overridesPath } : undefined;
  }

  get busy(): boolean {
    return this.state.status === "starting" || this.state.status === "stopping";
  }

  private setState(patch: Partial<GatewayState>): void {
    this.state = { ...this.state, ...patch };
    void vscode.commands.executeCommand("setContext", "apimLocal.running", this.state.status === "running");
    this.changed.fire(this.state);
  }

  private setConfig(config: GatewayConfig | undefined): void {
    this.config = config;
    this.configChanged.fire(config);
  }

  private addRequest(summary: RequestSummary): void {
    this.requests = [summary, ...this.requests.filter(r => r.id !== summary.id)].slice(0, GatewayController.MAX_REQUESTS);
    this.requestsChanged.fire();
  }

  private setRequests(list: RequestSummary[]): void {
    this.requests = list.slice(0, GatewayController.MAX_REQUESTS);
    this.requestsChanged.fire();
  }

  log(message: string): void {
    this.output.appendLine(`[apim-local] ${message}`);
  }

  workspaceFolder(): vscode.WorkspaceFolder | undefined {
    return vscode.workspace.workspaceFolders?.[0];
  }

  readSettings(): RawSettings | undefined {
    const folder = this.workspaceFolder();
    const c = vscode.workspace.getConfiguration("apimLocal", folder?.uri);
    return {
      mode: c.get<Mode>("mode", "local"),
      artifactsPath: c.get("artifactsPath", ""),
      localSettingsPath: c.get("localSettingsPath", ""),
      overridesPath: c.get("overridesPath", ""),
      port: c.get("port", 8080),
      autoStart: c.get("autoStart", false),
      generatedPath: c.get("generatedPath", "${workspaceFolder}/.apim-local/generated"),
      debugExpressions: c.get("debugExpressions", true),
      expressionSourceMapping: c.get<"policy" | "generated">("expressionSourceMapping", "policy"),
      env: c.get<Record<string, string>>("env", {}),
      local: { gateway: c.get("local.gateway", "tool"), dotnetPath: c.get("local.dotnetPath", "dotnet") },
      docker: { image: c.get("docker.image", "ghcr.io/jgarverick/apim-local:latest"), composeFile: c.get("docker.composeFile", ""), service: c.get("docker.service", "apim-local") },
      attach: { url: c.get("attach.url", "http://127.0.0.1:8080") },
    };
  }

  /** Starts a gateway in the configured mode, or attaches in attach mode. */
  async start(): Promise<void> {
    if (this.busy || this.state.status === "running") return;
    const raw = this.readSettings()!;
    if (raw.mode === "attach") return this.attach(raw.attach.url);

    if (!vscode.workspace.isTrusted) {
      void vscode.window.showWarningMessage("Starting a gateway runs code from this workspace, so it needs a trusted workspace. Attach to a running gateway instead, or trust the workspace.");
      return;
    }
    const folder = this.workspaceFolder();
    if (!folder) {
      void vscode.window.showWarningMessage("Open the folder with your APIOps artifacts to start a gateway.");
      return;
    }

    let settings: ResolvedSettings;
    try {
      settings = resolveSettings(raw, folder.uri.fsPath);
    } catch (err) {
      if (err instanceof SettingsError) return this.fail(raw.mode, err.message);
      throw err;
    }

    // Detect: a gateway may already be running on this port, from a terminal or compose.
    let port = raw.port;
    if (port !== 0) {
      const url = `http://127.0.0.1:${port}`;
      const found = await probe(url);
      if (found.kind === "gateway" || found.kind === "needs-key") {
        const detail = found.kind === "gateway" ? ` (apim-local ${found.info.version.split("+")[0]}, process ${found.info.processId})` : "";
        const choice = await vscode.window.showInformationMessage(
          `A gateway is already running on port ${port}${detail}. Attach to it instead of starting another?`, "Attach", "Start on a Free Port");
        if (choice === "Attach") return this.attach(url);
        if (choice !== "Start on a Free Port") return;
        port = 0;
      } else if (found.kind === "other") {
        this.log(`Port ${port} is in use by something else, so the gateway starts on a free port.`);
        port = 0;
      }
    }

    this.settings = settings;
    const host = { log: (line: string) => this.output.appendLine(line) };
    const runner: Runner = raw.mode === "docker" ? new DockerRunner(settings, port, host) : new LocalRunner(settings, port, host);
    await this.run(runner);
  }

  /** Connects to a running gateway by URL, with the key from secret storage. Prompts for a key when it needs one. */
  async attach(url?: string): Promise<void> {
    if (this.busy) return;
    if (this.state.status === "running") await this.stop();
    url ??= await vscode.window.showInputBox({
      title: "Attach to a running gateway",
      prompt: "The gateway's base URL",
      value: this.lastAttachUrl ?? this.readSettings()?.attach.url ?? "http://127.0.0.1:8080",
      validateInput: v => /^https?:\/\/[^/]+/.test(v.trim()) ? undefined : "Enter a URL such as http://127.0.0.1:8080",
    });
    if (!url) return;
    url = url.trim().replace(/\/+$/, "");
    this.lastAttachUrl = url;

    let key = await this.context.secrets.get(secretName(url));
    for (let attempt = 0; attempt < 2; attempt++) {
      try {
        this.settings = undefined;
        await this.run(new AttachRunner(url, key), /* rethrowKeyErrors */ true);
        return;
      } catch (err) {
        if (!(err instanceof GatewayHttpError && err.needsKey) || attempt > 0) return this.fail("attach", message(err));
        key = await vscode.window.showInputBox({
          title: `Management key for ${url}`,
          prompt: key ? "That key didn't work. Enter the gateway's management key (Gateway:ManagementKey)." : "This gateway needs its management key (Gateway:ManagementKey). It's kept in VS Code's secret storage.",
          password: true,
          ignoreFocusOut: true,
        });
        if (!key) return this.fail("attach", "Attaching needs the gateway's management key.", false);
        await this.context.secrets.store(secretName(url), key);
      }
    }
  }

  /** Connects to a gateway an Aspire AppHost started, with the URL and key the AppHost wrote. */
  async attachAspire(gateway?: AspireGateway): Promise<void> {
    if (this.busy) return;
    gateway ??= await this.aspireGateways.pick();
    if (gateway) {
      await this.aspireGateways.ready();
      await this.aspireGateways.refresh();
      gateway = this.aspireGateways.current.find(g => sameGateway(g, gateway!));
    }
    if (!gateway) {
      if (!this.aspireGateways.current.length) {
        void vscode.window.showInformationMessage(
          "No Aspire AppHost is running a gateway on artifacts in this workspace. Start the AppHost, and open the folder that has both the AppHost and the artifacts.");
      }
      return;
    }
    if (this.busy) return;
    if (this.state.status === "running") await this.stop();
    this.settings = undefined;
    await this.run(new AttachRunner(gateway.url, gateway.managementKey, gateway), false, gateway);
  }

  /** The Aspire gateways on the artifacts that this extension would start a gateway with. */
  ownAspireGateways(): AspireGateway[] {
    const folder = this.workspaceFolder()?.uri.fsPath;
    if (!folder) return this.aspireGateways.current;
    const artifacts = resolvePath(this.readSettings()?.artifactsPath ?? "", folder) || findArtifactsFolder(folder);
    return gatewaysOn(this.aspireGateways.current, artifacts);
  }

  async forgetAttachKey(): Promise<void> {
    const url = this.lastAttachUrl ?? this.readSettings()?.attach.url;
    if (url) await this.context.secrets.delete(secretName(url.replace(/\/+$/, "")));
    void vscode.window.showInformationMessage(`Forgot the management key for ${url}.`);
  }

  private async run(runner: Runner, rethrowKeyErrors = false, aspire?: AspireGateway): Promise<void> {
    this.runner = runner;
    this.aspire = aspire;
    this.setState({ status: "starting", mode: runner.mode, message: undefined, errorCount: 0, live: false, info: undefined, baseUrl: undefined, aspire: aspire?.name });
    runner.onUnexpectedExit = info => this.onUnexpectedExit(runner, info);
    try {
      const connection = await runner.start();
      if (this.runner !== runner) return;
      await this.connect(connection, runner);
    } catch (err) {
      const active = this.runner === runner;
      if (active) this.runner = undefined;
      await runner.stop().catch(() => undefined);
      if (!active) return;
      this.aspire = undefined;
      if (rethrowKeyErrors && err instanceof GatewayHttpError && err.needsKey) {
        this.setState({ status: "stopped" });
        throw err;
      }
      const lines = err instanceof StartError ? err.lastLines : [];
      this.fail(runner.mode, message(err), true, lines);
    }
  }

  /** Reads the gateway's info and configuration, checks the contract version, and opens the event stream. */
  private async connect(connection: Connection, runner: Runner): Promise<void> {
    const client = new GatewayClient(connection.baseUrl, connection.key, undefined, this.aspire !== undefined);
    const info = await client.info();
    if (this.runner !== runner) return;
    const check = checkApiVersion(info.apiVersion, info.version);
    if (!check.ok) throw new Error(check.message);

    const config = await client.config().catch(() => undefined);
    if (this.runner !== runner) return;
    if (this.aspire && !this.aspireGateways.listed.some(g => sameGateway(g, this.aspire!))) {
      await this.stop();
      return;
    }
    this.client = client;
    this.connection = connection;
    this.resolveRoots(info);
    this.events?.close();
    this.events = new EventStream(client.url("/_local/api/events"), client.headers(), {
      onEvent: e => {
        if (e.event === "config") void this.refreshConfig();
        else if (e.event === "request") { try { this.addRequest(JSON.parse(e.data) as RequestSummary); } catch { /* Ignore a malformed event. */ } }
        else if (e.event === "cleared") this.setRequests([]);
      },
      onConnection: live => {
        if (this.runner !== runner || this.state.status === "stopping") return;
        this.setState({ live });
        this.cancelAspireCheck();
        if (!live) this.scheduleAspireCheck(runner);
        // Catch up on requests missed while the stream was down.
        if (live) void client.request<RequestSummary[]>("GET", "/_local/api/requests?limit=" + GatewayController.MAX_REQUESTS).then(list => this.setRequests(list), () => undefined);
      },
    }, undefined, this.aspire !== undefined);
    this.events.start();

    const port = Number(new URL(connection.baseUrl).port) || undefined;
    this.log(`Gateway running at ${connection.baseUrl} (${connection.description}, apim-local ${info.version.split("+")[0]}).`);
    this.setState({
      status: "running", baseUrl: connection.baseUrl, port, info, description: connection.description,
      errorCount: config ? errorCount(config) : 0,
    });
    this.setConfig(config);
    if (!this.state.live) this.scheduleAspireCheck(runner);
  }

  private cancelAspireCheck(): void {
    this.aspireCheckGeneration++;
    if (this.aspireCheck) clearTimeout(this.aspireCheck);
    this.aspireCheck = undefined;
  }

  private scheduleAspireCheck(runner: Runner, failures = 0): void {
    const aspire = this.aspire;
    if (!aspire || this.aspireCheck) return;
    const generation = this.aspireCheckGeneration;
    this.aspireCheck = setTimeout(async () => {
      this.aspireCheck = undefined;
      const result = await probe(aspire.url, aspire.managementKey, 1500, true);
      if (generation !== this.aspireCheckGeneration || this.runner !== runner || this.state.live) return;
      if (result.kind === "gateway") {
        this.scheduleAspireCheck(runner);
      } else if (failures === 0) {
        this.scheduleAspireCheck(runner, 1);
      } else {
        await this.aspireGateways.refresh();
        if (generation !== this.aspireCheckGeneration || this.runner !== runner || this.state.live) return;
        if (!this.aspireGateways.current.some(g => sameGateway(g, aspire))) {
          this.log(`Aspire gateway ${aspire.name} is no longer reachable.`);
          await this.stop();
        } else {
          this.scheduleAspireCheck(runner);
        }
      }
    }, ASPIRE_DISCONNECTED_CHECK_MS);
  }

  /**
   * Works out where the artifacts and generated sources are on this machine. A local gateway reports its
   * own paths; a container's are mounted from the workspace; an attached gateway's paths are used when
   * they exist here, and otherwise the workspace's artifacts folder.
   */
  private resolveRoots(info: GatewayInfo): void {
    const exists = (p: string | null | undefined) => !!p && fs.existsSync(p);
    if (this.settings && info.inContainer) {
      this.artifactsRoot = this.settings.artifactsPath;
      this.generatedRoot = this.settings.generatedPath;
    } else if (this.aspire && info.inContainer) {
      // Aspire mounts the artifacts, but the generated sources stay in the container.
      this.artifactsRoot = this.aspire.artifactsPath;
      this.generatedRoot = undefined;
    } else {
      const folder = this.workspaceFolder()?.uri.fsPath;
      this.artifactsRoot = exists(info.paths?.artifacts) ? info.paths.artifacts : this.settings?.artifactsPath || (folder ? findArtifactsFolder(folder) : undefined);
      this.generatedRoot = exists(info.paths?.generated) ? info.paths.generated : this.settings?.generatedPath;
    }
  }

  private async refreshConfig(): Promise<void> {
    const config = await this.client?.config().catch(() => undefined);
    if (config && this.state.status === "running") {
      this.setState({ errorCount: errorCount(config) });
      this.setConfig(config);
    }
  }

  async stop(): Promise<void> {
    const runner = this.runner;
    if (!runner || this.state.status === "stopping") return;
    this.cancelAspireCheck();
    this.setState({ status: "stopping" });
    await this.beforeStop?.().catch(() => undefined);
    this.events?.close();
    this.events = undefined;
    try {
      await runner.stop();
      this.log(runner.mode === "attach" ? "Disconnected. The gateway is still running." : "Gateway stopped.");
    } finally {
      this.runner = undefined;
      this.client = undefined;
      this.connection = undefined;
      this.aspire = undefined;
      this.setState({ status: "stopped", live: false, aspire: undefined, baseUrl: undefined, port: undefined, info: undefined, errorCount: 0 });
      this.setConfig(undefined);
      this.setRequests([]);
    }
  }

  async restart(): Promise<void> {
    const mode = this.state.mode;
    const attachUrl = mode === "attach" ? this.state.baseUrl : undefined;
    const aspire = this.aspire;
    await this.stop();
    if (aspire) await this.attachAspire(aspire);
    else if (attachUrl) await this.attach(attachUrl);
    else await this.start();
  }

  async reload(): Promise<void> {
    const client = this.gateway;
    if (!client) {
      void vscode.window.showInformationMessage("The gateway isn't running.");
      return;
    }
    try {
      await client.reload();
      await this.refreshConfig();
      vscode.window.setStatusBarMessage("$(check) APIM Local: configuration reloaded", 3000);
    } catch (err) {
      void vscode.window.showErrorMessage(`Couldn't reload the configuration: ${message(err)}`);
    }
  }

  private onUnexpectedExit(runner: Runner, info: ExitInfo): void {
    if (this.runner !== runner) return;
    this.events?.close();
    this.events = undefined;
    this.runner = undefined;
    this.client = undefined;
    const text = `The gateway stopped unexpectedly${info.code != null ? ` (exit code ${info.code})` : ""}.`;
    this.setState({ status: "error", live: false, message: text, baseUrl: undefined, port: undefined });
    this.setConfig(undefined);
    this.log(text);
    const last = info.lastLines.slice(-5).join("\n");
    void vscode.window.showErrorMessage(text, { detail: last || undefined, modal: false }, "Restart", "Show Output").then(choice => {
      if (choice === "Restart") void this.start();
      if (choice === "Show Output") this.output.show(true);
    });
  }

  private fail(mode: Mode, text: string, notify = true, lastLines: string[] = []): void {
    this.log(text);
    this.setState({ status: "error", mode, message: text, live: false, aspire: undefined });
    if (!notify) return;
    void vscode.window.showErrorMessage(text, { detail: lastLines.slice(-5).join("\n") || undefined }, "Show Output").then(choice => {
      if (choice === "Show Output") this.output.show(true);
    });
  }

  async dispose(): Promise<void> {
    await this.stop().catch(() => undefined);
    this.aspireGateways.dispose();
    this.changed.dispose();
    this.configChanged.dispose();
    this.requestsChanged.dispose();
  }
}

function secretName(url: string): string {
  return `apimLocal.managementKey:${url}`;
}

function message(err: unknown): string {
  if (err instanceof GatewayNotFoundError || err instanceof StartError || err instanceof Error) return err.message;
  return String(err);
}
