import * as assert from "assert";
import * as fs from "fs";
import * as path from "path";
import { createRequire } from "module";
import { serve, waitFor } from "./server";
import { writeAspireFile } from "../aspireFile";
import type { AspireGateway } from "../../core/aspire";
import type { GatewayController as Controller } from "../../controller";
import type { AspireGateways as Gateways } from "../../aspire";
import type { GatewayDebugger as Debugger } from "../../debug/debugger";

type Listener<T> = (value: T) => void;
class Emitter<T> {
  private listeners: Listener<T>[] = [];
  event = (listener: Listener<T>) => {
    this.listeners.push(listener);
    return { dispose: () => { this.listeners = this.listeners.filter(l => l !== listener); } };
  };
  fire(value: T): void { for (const listener of this.listeners) listener(value); }
  dispose(): void { this.listeners = []; }
}

describe("Aspire discovery lifecycle", function () {
  this.timeout(15000);
  const folder = path.resolve(".aspire-lifecycle-test");
  const file = path.join(folder, ".apim-local", "aspire.json");
  const created = new Emitter<{ fsPath: string }>();
  const changed = new Emitter<{ fsPath: string }>();
  const deleted = new Emitter<{ fsPath: string }>();
  let findFiles: () => Promise<{ fsPath: string }[]> = async () => [];
  let AspireGateways: typeof Gateways;
  let GatewayController: typeof Controller;
  let GatewayDebugger: typeof Debugger;

  before(() => {
    const vscode = {
      EventEmitter: Emitter,
      workspace: {
        createFileSystemWatcher: () => ({
          onDidCreate: created.event, onDidChange: changed.event, onDidDelete: deleted.event, dispose() {},
        }),
        findFiles: () => findFiles(),
        workspaceFolders: [{ uri: { fsPath: folder } }],
        getConfiguration: () => ({ get: (_name: string, defaultValue: unknown) => defaultValue }),
        isTrusted: true,
      },
      commands: { executeCommand: async () => undefined },
      window: { showInformationMessage: async () => undefined, showErrorMessage: async () => undefined },
      extensions: { getExtension: () => ({ activate: async () => ({ initializationFinished: async () => undefined }) }) },
      debug: {
        onDidStartDebugSession: () => ({ dispose() {} }),
        onDidTerminateDebugSession: () => ({ dispose() {} }),
        startDebugging: async () => true,
      },
    };
    const load = createRequire(__filename);
    const moduleLoader = load("module") as { _load: (id: string, ...args: unknown[]) => unknown };
    const original = moduleLoader._load;
    moduleLoader._load = function (id, ...args) {
      return id === "vscode" ? vscode : original.call(this, id, ...args);
    };
    try {
      AspireGateways = (load("../../aspire") as typeof import("../../aspire")).AspireGateways;
      GatewayController = (load("../../controller") as typeof import("../../controller")).GatewayController;
      GatewayDebugger = (load("../../debug/debugger") as typeof import("../../debug/debugger")).GatewayDebugger;
    } finally {
      moduleLoader._load = original;
    }
  });

  beforeEach(() => {
    fs.mkdirSync(folder, { recursive: true });
    findFiles = async () => [];
  });
  afterEach(() => fs.rmSync(folder, { recursive: true, force: true }));

  const entry = (url: string): AspireGateway => ({ name: "apim", url, mode: "tool", artifactsPath: folder });
  const write = (gateway: AspireGateway) => {
    writeAspireFile(folder, gateway);
    changed.fire({ fsPath: file });
  };

  it("waits for initial discovery and does not restore a file deleted during the search", async () => {
    let finish!: (uris: { fsPath: string }[]) => void;
    findFiles = () => new Promise(resolve => { finish = resolve; });
    const gateways = new AspireGateways();
    let ready = false;
    const waiting = gateways.ready().then(() => { ready = true; });
    await Promise.resolve();
    assert.strictEqual(ready, false);
    deleted.fire({ fsPath: file });
    finish([{ fsPath: file }]);
    await waiting;
    assert.deepStrictEqual(gateways.listed, []);
    gateways.dispose();
  });

  it("rechecks a cached gateway before offering it", async () => {
    const server = await serve((_req, res) => res.end(JSON.stringify({ name: "apim-local" })));
    const gateways = new AspireGateways();
    try {
      await gateways.ready();
      write(entry(server.url));
      await waitFor(() => gateways.current.length === 1);
      await server.close();
      assert.strictEqual(await gateways.pick(), undefined);
      assert.deepStrictEqual(gateways.current, []);
    } finally {
      gateways.dispose();
      if (server.server.listening) await server.close();
    }
  });

  it("waits for discovery before choosing the gateway to debug", async () => {
    let finish!: () => void;
    const ready = new Promise<void>(resolve => { finish = resolve; });
    const gateway = entry("http://127.0.0.1:5000");
    let started = false;
    let attached = false;
    const controller = {
      current: { status: "stopped" },
      gateway: undefined as object | undefined,
      aspireGateways: { ready: () => ready, refresh: async () => undefined, pick: async () => gateway },
      ownAspireGateways: () => [gateway],
      attachAspire: async () => {
        attached = true;
        controller.gateway = {};
        controller.current = { status: "running", info: { processId: 1 } } as typeof controller.current;
      },
      start: async () => { started = true; },
      workspaceFolder: () => undefined,
      log() {},
    };
    const originalTimeout = global.setTimeout;
    global.setTimeout = ((fn: (...args: never[]) => void, ms?: number, ...args: never[]) => {
      const timer = originalTimeout(fn, ms, ...args);
      if (ms === 60000) timer.unref();
      return timer;
    }) as unknown as typeof setTimeout;
    const debuggerInstance = new GatewayDebugger(controller as never, {} as never);
    try {
      const result = debuggerInstance.debug();
      await new Promise(resolve => originalTimeout(resolve, 10));
      assert.strictEqual(started, false);
      assert.strictEqual(attached, false);
      finish();
      assert.strictEqual(await result, "attached");
      assert.strictEqual(attached, true);
      assert.strictEqual(started, false);
    } finally {
      debuggerInstance.dispose();
      global.setTimeout = originalTimeout;
    }
  });

  it("does not complete attachment after discovery removes the gateway", async () => {
    let release!: () => void;
    let configRequested = false;
    const server = await serve((req, res) => {
      if (req.url === "/_local/api/config") {
        configRequested = true;
        release = () => res.end("{}");
      } else res.end(JSON.stringify({ name: "apim-local", apiVersion: 1, version: "1.0", processId: 1 }));
    });
    const controller = new GatewayController({} as never, { appendLine() {} } as never);
    try {
      await controller.aspireGateways.ready();
      write(entry(server.url));
      await waitFor(() => controller.aspireGateways.current.length === 1);
      const attaching = controller.attachAspire();
      await waitFor(() => configRequested);
      fs.rmSync(file);
      deleted.fire({ fsPath: file });
      release();
      await attaching;
      assert.strictEqual(controller.current.status, "stopped");
      assert.strictEqual(controller.gateway, undefined);
    } finally {
      await controller.dispose();
      await server.close();
    }
  });

  it("keeps a reachable gateway during stream failures and disconnects when it stays dead", async () => {
    let alive = true;
    let probes = 0;
    const server = await serve((req, res) => {
      if (req.url === "/_local/api/events") { res.writeHead(503); res.end(); }
      else if (req.url === "/_local/api/info") {
        probes++;
        if (!alive) { res.writeHead(503); res.end(); }
        else res.end(JSON.stringify({ name: "apim-local", apiVersion: 1, version: "1.0", processId: 1 }));
      } else res.end("{}");
    });
    const originalTimeout = global.setTimeout;
    global.setTimeout = ((fn: (...args: never[]) => void, ms?: number, ...args: never[]) =>
      originalTimeout(fn, ms === 5000 ? 20 : ms, ...args)) as unknown as typeof setTimeout;
    const controller = new GatewayController({} as never, { appendLine() {} } as never);
    try {
      await controller.aspireGateways.ready();
      write(entry(server.url));
      await waitFor(() => controller.aspireGateways.current.length === 1);
      await controller.attachAspire();
      const initialProbes = probes;
      await waitFor(() => probes >= initialProbes + 2);
      assert.strictEqual(controller.current.status, "running");
      alive = false;
      await waitFor(() => controller.current.status === "stopped");
      assert.deepStrictEqual(controller.aspireGateways.current, []);
    } finally {
      await controller.dispose();
      global.setTimeout = originalTimeout;
      await server.close();
    }
  });
});
