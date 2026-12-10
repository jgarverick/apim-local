import * as assert from "assert";
import { ChildProcess } from "child_process";
import { EventEmitter } from "events";
import { ExecResult, killTrackedWindowsProcesses, killWindowsProcessTree, parseProcessSnapshot, ProcessInfo, trackDescendantProcesses, waitForExit } from "../../runners/process";

describe("Windows process cleanup", () => {
  it("tracks descendants across snapshots, deepest-first, and ignores unrelated or reused PIDs", () => {
    const processes: ProcessInfo[] = [
      { ProcessId: 31, ParentProcessId: 30, StartTimeMicros: "16" },
      { ProcessId: 21, ParentProcessId: 20, StartTimeMicros: "13" },
      { ProcessId: 20, ParentProcessId: 10, StartTimeMicros: "11" },
      { ProcessId: 22, ParentProcessId: 10, StartTimeMicros: "12" },
      { ProcessId: 40, ParentProcessId: 41, StartTimeMicros: "5" },
      { ProcessId: 10, ParentProcessId: 10, StartTimeMicros: "10" },
    ];

    const initial = trackDescendantProcesses(10, processes);
    const later = trackDescendantProcesses(10, [
      { ProcessId: 31, ParentProcessId: 30, StartTimeMicros: "16" },
      { ProcessId: 30, ParentProcessId: 20, StartTimeMicros: "14" },
      { ProcessId: 20, ParentProcessId: 10, StartTimeMicros: "11" },
      { ProcessId: 22, ParentProcessId: 10, StartTimeMicros: "99" },
      { ProcessId: 10, ParentProcessId: 10, StartTimeMicros: "10" },
    ], initial);
    assert.deepStrictEqual(later.map(({ ProcessId }) => ProcessId), [31, 21, 30, 20, 22]);
    assert.strictEqual(later.find(({ ProcessId }) => ProcessId === 22)!.StartTimeMicros, "12");
  });

  it("does not extend the saved tree when a known parent has disappeared", () => {
    const tracked: ProcessInfo[] = [{ ProcessId: 20, ParentProcessId: 10, StartTimeMicros: "3" }];
    const result = trackDescendantProcesses(10, [
      { ProcessId: 10, ParentProcessId: 10, StartTimeMicros: "6" },
      { ProcessId: 30, ParentProcessId: 20, StartTimeMicros: "7" },
    ], tracked, "6");
    assert.deepStrictEqual(result, tracked);
  });

  it("does not adopt an older process whose parent PID was reused", () => {
    const result = trackDescendantProcesses(10, [
      { ProcessId: 10, ParentProcessId: 10, StartTimeMicros: "200" },
      { ProcessId: 30, ParentProcessId: 10, StartTimeMicros: "100" },
      { ProcessId: 31, ParentProcessId: 10, StartTimeMicros: "201" },
    ]);
    assert.deepStrictEqual(result.map(({ ProcessId }) => ProcessId), [31]);
  });

  it("preserves microsecond process timestamps without converting them to unsafe numbers", () => {
    const startTimeMicros = "63899012345678901";
    assert.deepStrictEqual(parseProcessSnapshot(JSON.stringify({
      ProcessId: 20,
      ParentProcessId: 10,
      StartTimeMicros: startTimeMicros,
    })), [{ ProcessId: 20, ParentProcessId: 10, StartTimeMicros: startTimeMicros }]);
  });

  it("uses the captured creation timestamp as a kill guard", async () => {
    const commands: string[][] = [];
    const run = async (_command: string, args: string[]): Promise<ExecResult> => {
      commands.push(args);
      return { code: 0, stdout: "", stderr: "" };
    };

    await killTrackedWindowsProcesses([{ ProcessId: 21, ParentProcessId: 20, StartTimeMicros: "13380123456789000" }], run);
    assert.match(commands[0][3], /ticks\.Substring\(0,\$ticks\.Length-1\) -eq '13380123456789000'/);
  });

  it("does not taskkill the root after its exit is observed", async () => {
    const commands: string[][] = [];
    const run = async (_command: string, args: string[]): Promise<ExecResult> => {
      commands.push(args);
      return { code: 0, stdout: "", stderr: "" };
    };
    await killWindowsProcessTree(10, "6", [], () => false, () => undefined, run);
    assert.deepStrictEqual(commands, []);
  });

  it("uses the captured root start time instead of taskkill when stopping a live root", async () => {
    const commands: string[][] = [];
    const run = async (_command: string, args: string[]): Promise<ExecResult> => {
      commands.push(args);
      return { code: 0, stdout: "", stderr: "" };
    };
    await killWindowsProcessTree(10, "63899012345678901", [], () => true, () => undefined, run);
    assert.strictEqual(commands.length, 1);
    assert.strictEqual(commands[0][0], "-NoProfile");
    assert.match(commands[0][3], /Get-Process -Id 10/);
    assert.match(commands[0][3], /-eq '63899012345678901'/);
  });

  it("removes exit listeners when a process wait times out", async () => {
    const child = new EventEmitter() as ChildProcess;
    Object.assign(child, { exitCode: null, signalCode: null });
    for (let i = 0; i < 5; i++) {
      assert.strictEqual(await waitForExit(child, 0), false);
      assert.strictEqual(child.listenerCount("exit"), 0);
    }
  });
});
