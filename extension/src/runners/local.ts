import { ChildProcess } from "child_process";
import * as fs from "fs";
import { GatewayClient } from "../core/client";
import { CommandLine, ToolLookup, localCommand, newManagementKey } from "../core/commands";
import { LineSplitter, RecentLines, parseReadyLine } from "../core/ready";
import { ResolvedSettings } from "../core/settings";
import { killTree, spawnGroup, waitForExit } from "./process";
import { Connection, Runner, RunnerHost, STOP_GRACE_MS, StartError } from "./runner";

/** Runs the gateway as a .NET process: the .NET tool, a DLL, or a project with `dotnet run`. */
export class LocalRunner implements Runner {
  readonly mode = "local" as const;
  onUnexpectedExit?: Runner["onUnexpectedExit"];

  private child?: ChildProcess;
  private client?: GatewayClient;
  private stopping = false;
  private readonly recent = new RecentLines();

  constructor(
    private readonly settings: ResolvedSettings,
    private readonly port: number,
    private readonly host: RunnerHost,
    private readonly tools?: ToolLookup,
  ) {}

  async start(): Promise<Connection> {
    const key = newManagementKey();
    const cl: CommandLine = localCommand(this.settings, this.port, key, this.tools);
    const isProject = cl.args[0] === "run";
    // dotnet run can leave build servers behind, which would outlive Stop.
    const env = isProject
      ? { ...cl.env, MSBUILDDISABLENODEREUSE: "1", DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER: "1", UseSharedCompilation: "false" }
      : cl.env;
    fs.mkdirSync(this.settings.generatedPath, { recursive: true });

    this.host.log(`Starting the gateway from ${cl.description}`);
    this.host.log(`> ${[cl.command, ...cl.args].map(quote).join(" ")}`);
    const child = spawnGroup(cl.command, cl.args, { ...process.env, ...env }, this.settings.workspaceFolder);
    this.child = child;

    const ready = await new Promise<string>((resolve, reject) => {
      const timeoutMs = isProject ? 180_000 : 60_000;
      const timer = setTimeout(() => {
        reject(new StartError(`The gateway didn't report that it was ready within ${timeoutMs / 1000} seconds.`, this.recent.get()));
      }, timeoutMs);
      let settled = false;
      const done = (fn: () => void) => { if (!settled) { settled = true; clearTimeout(timer); fn(); } };

      const onLine = (line: string) => {
        this.recent.add(line);
        this.host.log(line);
        const info = parseReadyLine(line);
        if (info) done(() => resolve(info.url));
      };
      for (const stream of [child.stdout!, child.stderr!]) {
        const splitter = new LineSplitter();
        stream.setEncoding("utf8");
        stream.on("data", (chunk: string) => splitter.push(chunk).forEach(onLine));
        stream.on("end", () => splitter.flush().forEach(onLine));
      }
      child.on("error", err => done(() => reject(new StartError(
        (err as NodeJS.ErrnoException).code === "ENOENT"
          ? `Couldn't run ${cl.command}. Check that it's installed and on PATH, or set apimLocal.local.dotnetPath.`
          : `Couldn't start the gateway: ${err.message}`))));
      child.on("exit", code => {
        if (settled) {
          if (!this.stopping) this.onUnexpectedExit?.({ code, lastLines: this.recent.get() });
          return;
        }
        done(() => reject(new StartError(`The gateway exited with code ${code} before it was ready.`, this.recent.get())));
      });
    }).catch(async err => {
      await killTree(child);
      throw err;
    });

    this.client = new GatewayClient(ready, key);
    return { baseUrl: ready, key, pid: child.pid, description: cl.description };
  }

  async stop(): Promise<void> {
    const child = this.child;
    if (!child) return;
    this.stopping = true;
    if (child.exitCode === null && child.signalCode === null) {
      await this.client?.shutdown().catch(() => undefined);
      if (!(await waitForExit(child, STOP_GRACE_MS))) this.host.log("The gateway didn't stop within 5 seconds, so it was killed.");
    }
    // Also stops anything left in the process group, such as dotnet run's child.
    await killTree(child);
    this.child = undefined;
  }
}

function quote(arg: string): string {
  return /[\s"]/.test(arg) ? `"${arg.replace(/"/g, '\\"')}"` : arg;
}
