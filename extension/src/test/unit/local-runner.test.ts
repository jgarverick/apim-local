import * as assert from "assert";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import { GatewayClient } from "../../core/client";
import { resolveSettings } from "../../core/settings";
import { LocalRunner } from "../../runners/local";
import { isRunning } from "../../runners/process";
import { ExitInfo, StartError } from "../../runners/runner";
import { makeArtifacts, rawSettings } from "./settings.test";
import { waitFor } from "./server";

const FAKE = path.resolve(__dirname, "../../../test-fixtures/fake-gateway.dll");

describe("LocalRunner", function () {
  this.timeout(20000);
  let root: string;
  const lines: string[] = [];
  const host = { log: (l: string) => lines.push(l) };

  beforeEach(() => {
    root = fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-test-"));
    makeArtifacts(path.join(root, "artifacts"));
    lines.length = 0;
    delete process.env.FAKE_GATEWAY;
  });
  afterEach(() => {
    delete process.env.FAKE_GATEWAY;
    fs.rmSync(root, { recursive: true, force: true });
  });

  const runner = (port = 0) => new LocalRunner(
    resolveSettings(rawSettings({ local: { gateway: FAKE, dotnetPath: process.execPath } }), root), port, host);

  it("starts on a free port, waits for the ready line, and stops cleanly", async () => {
    const r = runner(0);
    const c = await r.start();
    assert.match(c.baseUrl, /^http:\/\/127\.0\.0\.1:\d+$/);
    assert.notStrictEqual(new URL(c.baseUrl).port, "0");
    const info = await new GatewayClient(c.baseUrl, c.key).info() as unknown as { args: string[]; processId: number };
    assert.deepStrictEqual(info.args.slice(0, 2), ["--artifacts", path.join(root, "artifacts")]);
    assert.ok(lines.some(l => l.includes("fake: listening")), "output reaches the output channel");
    assert.ok(fs.existsSync(path.join(root, ".apim-local", "generated")), "creates the generated folder");

    await r.stop();
    assert.ok(!isRunning(info.processId), "the gateway process is gone");
  });

  it("quotes logged arguments containing backslashes and quotes", async () => {
    const workspace = path.join(root, process.platform === "win32" ? "workspace quoted" : String.raw`workspace \"quoted`);
    const artifacts = makeArtifacts(path.join(workspace, "artifacts"));
    const r = new LocalRunner(
      resolveSettings(rawSettings({
        artifactsPath: artifacts,
        local: { gateway: FAKE, dotnetPath: process.execPath },
      }), workspace),
      0,
      host,
    );
    await r.start();
    try {
      assert.ok(lines.some(line => line.includes(JSON.stringify(artifacts))));
    } finally {
      await r.stop();
    }
  });

  it("requires the key it generated", async () => {
    const r = runner();
    const c = await r.start();
    try {
      await assert.rejects(new GatewayClient(c.baseUrl).info(), /management key/);
      assert.ok(c.key && c.key.length >= 24);
    } finally {
      await r.stop();
    }
  });

  it("kills a gateway that ignores shutdown after 5 seconds", async () => {
    process.env.FAKE_GATEWAY = "ignore-shutdown";
    const r = runner();
    const c = await r.start();
    const t0 = Date.now();
    await r.stop();
    assert.ok(Date.now() - t0 >= 4900, "waited for the grace period");
    assert.ok(!isRunning(c.pid!));
    assert.ok(lines.some(l => /killed/.test(l)));
  });

  it("leaves no child process behind", async () => {
    process.env.FAKE_GATEWAY = "child";
    const r = runner();
    const c = await r.start();
    const info = await new GatewayClient(c.baseUrl, c.key).info() as unknown as { childPid: number };
    assert.ok(isRunning(info.childPid));
    await r.stop();
    await waitFor(() => !isRunning(info.childPid), 3000);
  });

  it("reports a gateway that exits before it's ready, with its last lines", async () => {
    process.env.FAKE_GATEWAY = "exit-early";
    await assert.rejects(runner().start(), (e: unknown) =>
      e instanceof StartError && /exited with code 3/.test(e.message) && e.lastLines.includes("fake: failing before ready"));
  });

  it("reports a crash after it's ready", async () => {
    process.env.FAKE_GATEWAY = "crash";
    const r = runner();
    let exit: ExitInfo | undefined;
    r.onUnexpectedExit = info => { exit = info; };
    await r.start();
    await waitFor(() => exit !== undefined, 5000);
    assert.strictEqual(exit!.code, 134);
    assert.ok(exit!.lastLines.includes("fake: unhandled exception"));
    await r.stop();
  });

  it("explains a missing dotnet", async () => {
    const r = new LocalRunner(resolveSettings(rawSettings({ local: { gateway: FAKE, dotnetPath: path.join(root, "no-dotnet") } }), root), 0, host);
    await assert.rejects(r.start(), /Couldn't run .*no-dotnet.*apimLocal\.local\.dotnetPath/);
  });
});
