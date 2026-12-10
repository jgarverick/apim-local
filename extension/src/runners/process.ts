import { ChildProcess, spawn } from "child_process";

export interface ExecResult {
  code: number | null;
  stdout: string;
  stderr: string;
}

export interface ProcessInfo {
  ProcessId: number;
  ParentProcessId: number;
  StartTimeMicros: string;
}

/** Runs a command to completion and collects its output. Rejects only when it can't start. */
export function exec(command: string, args: string[], options: { env?: NodeJS.ProcessEnv; cwd?: string; timeoutMs?: number } = {}): Promise<ExecResult> {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, { cwd: options.cwd, env: options.env ?? process.env, windowsHide: true });
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", d => { stdout += d; });
    child.stderr.on("data", d => { stderr += d; });
    const timer = options.timeoutMs ? setTimeout(() => child.kill(), options.timeoutMs) : undefined;
    child.on("error", err => { if (timer) clearTimeout(timer); reject(err); });
    child.on("close", code => { if (timer) clearTimeout(timer); resolve({ code, stdout, stderr }); });
  });
}

/**
 * Starts a long-running process in its own process group on macOS and Linux, so stopping it also stops
 * anything it started (such as the gateway under `dotnet run`).
 */
export function spawnGroup(command: string, args: string[], env: NodeJS.ProcessEnv, cwd: string): ChildProcess {
  return spawn(command, args, {
    cwd,
    env,
    detached: process.platform !== "win32",
    windowsHide: true,
    stdio: ["ignore", "pipe", "pipe"],
  });
}

/** Tracks descendants deepest-first, retaining their start times to protect against PID reuse. */
export function trackDescendantProcesses(
  rootPid: number,
  processes: readonly ProcessInfo[],
  previouslyTracked: readonly ProcessInfo[] = [],
  expectedRootStartTimeMicros?: string,
): ProcessInfo[] {
  const live = new Map(processes.map(info => [info.ProcessId, info]));
  const root = live.get(rootPid);
  if (!root || (expectedRootStartTimeMicros && root.StartTimeMicros !== expectedRootStartTimeMicros)) {
    return [...previouslyTracked];
  }
  const tracked = new Map(previouslyTracked.map(info => [info.ProcessId, info]));
  const parents = new Set([rootPid, ...tracked.keys()]);

  let changed = true;
  while (changed) {
    changed = false;
    for (const info of processes) {
      if (info.ProcessId === rootPid) continue;
      if (!parents.has(info.ParentProcessId)) continue;
      const currentParent = live.get(info.ParentProcessId);
      const knownParent = tracked.get(info.ParentProcessId);
      if (!currentParent || info.StartTimeMicros < currentParent.StartTimeMicros) continue;
      if (info.ParentProcessId !== rootPid && knownParent && knownParent.StartTimeMicros !== currentParent.StartTimeMicros) continue;
      const existing = tracked.get(info.ProcessId);
      if (existing && existing.StartTimeMicros !== info.StartTimeMicros) continue;
      if (!existing) {
        tracked.set(info.ProcessId, info);
        changed = true;
      }
      if (!parents.has(info.ProcessId)) {
        parents.add(info.ProcessId);
        changed = true;
      }
    }
  }
  const depth = new Map<number, number>();
  depth.set(rootPid, 0);
  for (let pass = 0; pass < tracked.size; pass++) {
    for (const info of tracked.values()) {
      const parentDepth = depth.get(info.ParentProcessId);
      if (parentDepth !== undefined && !depth.has(info.ProcessId)) depth.set(info.ProcessId, parentDepth + 1);
    }
  }
  return [...tracked.values()].sort((a, b) => (depth.get(b.ProcessId) ?? 0) - (depth.get(a.ProcessId) ?? 0));
}

/** Takes a process snapshot while the root is still present, optionally extending an earlier snapshot. */
export interface DescendantSnapshot {
  descendants: ProcessInfo[];
  rootStartTimeMicros: string;
}

export function parseProcessSnapshot(stdout: string): ProcessInfo[] {
  const parsed: unknown = JSON.parse(stdout.trim());
  return (Array.isArray(parsed) ? parsed : [parsed]).filter((item): item is ProcessInfo =>
    typeof item === "object" && item !== null &&
    Number.isSafeInteger((item as ProcessInfo).ProcessId) &&
    Number.isSafeInteger((item as ProcessInfo).ParentProcessId) &&
    typeof (item as ProcessInfo).StartTimeMicros === "string" &&
    /^\d+$/.test((item as ProcessInfo).StartTimeMicros));
}

export async function getDescendantProcesses(
  rootPid: number,
  previouslyTracked: readonly ProcessInfo[] = [],
  expectedRootStartTimeMicros?: string,
  timeoutMs = 3000,
): Promise<DescendantSnapshot> {
  const command = "Get-CimInstance Win32_Process | ForEach-Object { $ticks=$_.CreationDate.ToUniversalTime().Ticks.ToString(); [pscustomobject]@{ ProcessId=$_.ProcessId; ParentProcessId=$_.ParentProcessId; StartTimeMicros=$ticks.Substring(0,$ticks.Length-1) } } | ConvertTo-Json -Compress";
  const result = await exec("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", command], { timeoutMs });
  if (result.code !== 0) throw new Error(result.stderr.trim() || `PowerShell exited with code ${result.code}.`);
  const processes = parseProcessSnapshot(result.stdout);
  const root = processes.find(info => info.ProcessId === rootPid);
  if (!root || (expectedRootStartTimeMicros && root.StartTimeMicros !== expectedRootStartTimeMicros)) {
    throw new Error("The gateway process exited or its PID was reused before its process tree could be inspected.");
  }
  return {
    descendants: trackDescendantProcesses(rootPid, processes, previouslyTracked, root.StartTimeMicros),
    rootStartTimeMicros: root.StartTimeMicros,
  };
}

/** Kills tracked Windows processes only when their original process start time still matches. */
export async function killTrackedWindowsProcesses(
  descendants: readonly ProcessInfo[],
  run: typeof exec = exec,
): Promise<void> {
  for (const { ProcessId, StartTimeMicros } of descendants) {
    const script = `$p=Get-Process -Id ${ProcessId} -ErrorAction SilentlyContinue; if ($p) { $ticks=$p.StartTime.ToUniversalTime().Ticks.ToString(); if ($ticks.Substring(0,$ticks.Length-1) -eq '${StartTimeMicros}') { $p.Kill() } }`;
    await run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script]).catch(() => undefined);
  }
}

export async function killWindowsProcessTree(
  rootPid: number,
  rootStartTimeMicros: string | undefined,
  descendants: readonly ProcessInfo[],
  rootIsRunning: () => boolean,
  killRootWithoutSnapshot: () => void,
  run: typeof exec = exec,
): Promise<void> {
  await killTrackedWindowsProcesses(descendants, run);
  if (!rootIsRunning()) return;
  if (!rootStartTimeMicros) {
    killRootWithoutSnapshot();
    return;
  }
  const script = `$p=Get-Process -Id ${rootPid} -ErrorAction SilentlyContinue; if ($p) { $ticks=$p.StartTime.ToUniversalTime().Ticks.ToString(); if ($ticks.Substring(0,$ticks.Length-1) -eq '${rootStartTimeMicros}') { $p.Kill() } }`;
  await run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script]).catch(() => undefined);
}

/** Kills a process and its children: the process group on macOS and Linux, saved identities on Windows. */
export async function killTree(
  child: ChildProcess,
  descendants: readonly ProcessInfo[] = [],
  rootStartTimeMicros?: string,
): Promise<void> {
  if (child.pid === undefined) return;
  if (process.platform === "win32") {
    await killWindowsProcessTree(
      child.pid,
      rootStartTimeMicros,
      descendants,
      () => child.exitCode === null && child.signalCode === null,
      () => { try { child.kill("SIGKILL"); } catch { /* Already gone. */ } },
    );
    await waitForExit(child, 2000);
    return;
  }
  try { process.kill(-child.pid, "SIGKILL"); } catch { /* Already gone. */ }
  try { child.kill("SIGKILL"); } catch { /* Already gone. */ }
  // Wait until the process is reaped, so it's really gone when Stop returns.
  await waitForExit(child, 2000);
}

/** Resolves true if the process exits within the timeout, false otherwise. */
export function waitForExit(child: ChildProcess, timeoutMs: number): Promise<boolean> {
  if (child.exitCode !== null || child.signalCode !== null) return Promise.resolve(true);
  return new Promise(resolve => {
    const finish = (exited: boolean) => {
      clearTimeout(timer);
      child.removeListener("exit", onExit);
      resolve(exited);
    };
    const onExit = () => finish(true);
    const timer = setTimeout(() => finish(false), timeoutMs);
    child.once("exit", onExit);
    if (child.exitCode !== null || child.signalCode !== null) finish(true);
  });
}

/** True when a process with this ID is still running. */
export function isRunning(pid: number): boolean {
  try { process.kill(pid, 0); return true; } catch (err) { return (err as NodeJS.ErrnoException).code === "EPERM"; }
}
