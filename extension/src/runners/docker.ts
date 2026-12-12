import { ChildProcess, spawn } from "child_process";
import * as fs from "fs";
import { GatewayClient, GatewayHttpError } from "../core/client";
import {
  COMPOSE_KEY_ENV, CONTAINER_PORT, composeArgs, containerName, dockerRunArgs, dockerRunEnv, newManagementKey, parseDockerPort,
} from "../core/commands";
import { LineSplitter, RecentLines, parseReadyLine } from "../core/ready";
import { ResolvedSettings } from "../core/settings";
import { exec, waitForExit } from "./process";
import { Connection, Runner, RunnerHost, STOP_GRACE_MS, StartError } from "./runner";

/**
 * Runs the gateway in a container: `docker run` with the workspace mounted, or `docker compose up` when
 * a compose file is set. Container logs stream to the output channel.
 */
export class DockerRunner implements Runner {
  readonly mode = "docker" as const;
  onUnexpectedExit?: Runner["onUnexpectedExit"];

  private containerId?: string;
  private logs?: ChildProcess;
  private client?: GatewayClient;
  private stopping = false;
  private readonly recent = new RecentLines();

  constructor(
    private readonly settings: ResolvedSettings,
    private readonly port: number,
    private readonly host: RunnerHost,
    private readonly docker = "docker",
  ) {}

  private get compose(): boolean {
    return !!this.settings.docker.composeFile;
  }

  async start(): Promise<Connection> {
    await this.checkDocker();
    const key = newManagementKey();
    const s = this.settings;
    fs.mkdirSync(s.generatedPath, { recursive: true });

    let hostPort: number | undefined;
    if (this.compose) {
      const env = { ...process.env, [COMPOSE_KEY_ENV]: key };
      await this.run(composeArgs(s, "up", "--detach", s.docker.service), env, "docker compose up");
      this.containerId = (await this.run(composeArgs(s, "ps", "--quiet", s.docker.service), env, "docker compose ps")).trim().split(/\s+/)[0];
      hostPort = parseDockerPort(await this.run(composeArgs(s, "port", s.docker.service, String(CONTAINER_PORT)), env, "docker compose port"));
      if (!this.containerId) throw new StartError(`docker compose didn't start the ${s.docker.service} service.`);
    } else {
      const name = containerName(s.workspaceFolder);
      await exec(this.docker, ["rm", "--force", name]).catch(() => undefined);
      const env = { ...process.env, ...dockerRunEnv(s, key) };
      this.host.log(`Starting ${s.docker.image} as ${name}`);
      this.containerId = (await this.run(dockerRunArgs(s, this.port, key), env, "docker run")).trim();
      hostPort = this.port || parseDockerPort(await this.run(["port", name, `${CONTAINER_PORT}/tcp`], process.env, "docker port"));
    }
    if (!hostPort) {
      await this.removeContainer();
      throw new StartError(`Couldn't find the port Docker published for the gateway's port ${CONTAINER_PORT}.`);
    }

    const baseUrl = `http://127.0.0.1:${hostPort}`;
    this.client = new GatewayClient(baseUrl, key);
    try {
      await this.waitUntilReady(this.client);
    } catch (err) {
      await this.removeContainer();
      throw err;
    }
    return { baseUrl, key, containerId: this.containerId, description: this.compose ? `docker compose service ${s.docker.service}` : s.docker.image };
  }

  /** Streams the container's logs and waits for the ready line, or for /_local/health to answer. */
  private waitUntilReady(client: GatewayClient): Promise<void> {
    const logs = spawn(this.docker, ["logs", "--follow", this.containerId!], { windowsHide: true });
    this.logs = logs;
    return new Promise<void>((resolve, reject) => {
      let settled = false;
      const done = (fn: () => void) => { if (!settled) { settled = true; clearTimeout(timer); clearInterval(poll); fn(); } };
      const timer = setTimeout(() => done(() => reject(new StartError("The gateway container didn't become ready within 90 seconds.", this.recent.get()))), 90_000);
      // A 503 means the gateway is up but its configuration hasn't loaded yet; the errors show in the views.
      const poll = setInterval(() => {
        client.health(1000).then(() => done(resolve), err => { if (err instanceof GatewayHttpError && err.status === 503) done(resolve); });
      }, 1000);

      const onLine = (line: string) => {
        this.recent.add(line);
        this.host.log(line);
        if (parseReadyLine(line)) done(resolve);
      };
      for (const stream of [logs.stdout, logs.stderr]) {
        const splitter = new LineSplitter();
        stream.setEncoding("utf8");
        stream.on("data", (chunk: string) => splitter.push(chunk).forEach(onLine));
      }
      logs.on("exit", code => {
        if (settled) {
          if (!this.stopping) this.onUnexpectedExit?.({ code, lastLines: this.recent.get() });
          return;
        }
        done(() => reject(new StartError("The gateway container stopped before it was ready.", this.recent.get())));
      });
    });
  }

  async stop(): Promise<void> {
    if (!this.containerId) return;
    this.stopping = true;
    await this.client?.shutdown().catch(() => undefined);
    if (this.logs && !(await waitForExit(this.logs, STOP_GRACE_MS))) {
      this.host.log("The gateway didn't stop within 5 seconds, so the container was removed.");
    }
    await this.removeContainer();
  }

  private async removeContainer(): Promise<void> {
    this.logs?.kill();
    if (this.compose) {
      await exec(this.docker, composeArgs(this.settings, "down"), { env: { ...process.env, [COMPOSE_KEY_ENV]: "" } }).catch(() => undefined);
    } else if (this.containerId) {
      await exec(this.docker, ["rm", "--force", this.containerId]).catch(() => undefined);
      // --rm may already be removing it; wait until it's gone, so Stop leaves no container behind.
      for (let i = 0; i < 50; i++) {
        const r = await exec(this.docker, ["ps", "--all", "--quiet", "--filter", `id=${this.containerId}`]).catch(() => undefined);
        if (!r || r.code !== 0 || !r.stdout.trim()) break;
        await new Promise(resolve => setTimeout(resolve, 100));
      }
    }
    this.containerId = undefined;
  }

  private async checkDocker(): Promise<void> {
    let result;
    try {
      result = await exec(this.docker, ["version", "--format", "{{.Server.Version}}"], { timeoutMs: 15000 });
    } catch {
      throw new StartError("Couldn't run docker. Install Docker, or set apimLocal.mode to local.");
    }
    if (result.code !== 0) {
      throw new StartError(`Docker isn't running, or this user can't reach it: ${result.stderr.trim().split(/\r?\n/)[0] ?? ""}`);
    }
  }

  private async run(args: string[], env: NodeJS.ProcessEnv, label: string): Promise<string> {
    const result = await exec(this.docker, args, { env, cwd: this.settings.workspaceFolder });
    for (const line of result.stderr.split(/\r?\n/).filter(Boolean)) this.host.log(line);
    if (result.code !== 0) {
      throw new StartError(`${label} failed with exit code ${result.code}.`, result.stderr.trim().split(/\r?\n/).slice(-20));
    }
    return result.stdout;
  }
}
