import * as assert from "assert";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import { gatewaysOn, isLoopback, loopbackOrigin, parseAspireFile, sameGateway } from "../../core/aspire";

const container = "711b90d1a788071fef4e26aac0ab9df82f01d81cd2d563e2ae0cdbabd905132b";
const entry = { name: "apim", url: "http://localhost:5000/", managementKey: "key", mode: "container", containerId: container, artifactsPath: "/src/artifacts", appHostProcessId: 1 };
const file = (...gateways: unknown[]) => JSON.stringify({ version: 1, gateways });

describe("aspire.json", () => {
  it("reads the gateways the hosting package wrote", () => {
    const [g] = parseAspireFile(file(entry));
    assert.strictEqual(g.name, "apim");
    assert.strictEqual(g.url, "http://localhost:5000");
    assert.strictEqual(g.managementKey, "key");
    assert.strictEqual(g.containerId, container);
    assert.strictEqual(g.artifactsPath, "/src/artifacts");
  });

  it("ignores text that isn't JSON, other versions, and entries that aren't valid", () => {
    assert.deepStrictEqual(parseAspireFile("{"), []);
    assert.deepStrictEqual(parseAspireFile("null"), []);
    assert.deepStrictEqual(parseAspireFile(JSON.stringify({ version: 2, gateways: [entry] })), []);
    assert.deepStrictEqual(parseAspireFile(file(null, {}, { ...entry, mode: "other" }, { ...entry, name: 3 })), []);
  });

  it("accepts only addresses on this machine", () => {
    const loopback = ["http://localhost:1", "https://127.0.0.1:2", "http://[::1]:3", "http://apim.dev.localhost:4"];
    for (const url of loopback) {
      assert.strictEqual(loopbackOrigin(url), url);
      assert.ok(isLoopback(url), url);
    }
    const invalid = [
      "http://example.com", "http://127.0.0.1.example.com", "http://localhost.example.com",
      "file:///etc/passwd", "nope", "http://localhost:1/other", "http://localhost:1/?a=b",
      "http://localhost:1/#a", "http://localhost:1?", "http://localhost:1#", "http://user@localhost:1",
      "http://localhost/api", "http://localhost/?next=/",
    ];
    for (const url of invalid) {
      assert.strictEqual(loopbackOrigin(url), undefined, url);
      assert.ok(!isLoopback(url), url);
    }
    assert.deepStrictEqual(parseAspireFile(file({ ...entry, url: "http://example.com" })), []);
    assert.deepStrictEqual(parseAspireFile(file({ ...entry, url: "http://localhost/_local" })), []);
  });

  it("uses the parsed origin for discovery requests", () => {
    const [gateway] = parseAspireFile(file({ ...entry, url: "HTTP://LOCALHOST:80/" }));
    assert.strictEqual(gateway.url, "http://localhost");
  });

  it("drops a container ID that isn't an ID, because it goes on a command line", () => {
    assert.strictEqual(parseAspireFile(file({ ...entry, containerId: "--privileged" }))[0].containerId, undefined);
  });

  it("finds the gateways on one artifacts folder, however its path is written", () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-aspire-"));
    try {
      for (const name of ["orders", "billing"]) fs.mkdirSync(path.join(root, name));
      fs.symlinkSync(path.join(root, "orders"), path.join(root, "link"), "junction");
      const gateways = ["orders", "billing"].flatMap(name => parseAspireFile(file({ ...entry, name, artifactsPath: path.join(root, name) })));
      const names = (folder?: string) => gatewaysOn(gateways, folder).map(g => g.name);
      assert.deepStrictEqual(names(path.join(root, "orders") + path.sep), ["orders"]);
      assert.deepStrictEqual(names(path.join(root, "link")), ["orders"]);
      assert.deepStrictEqual(names(path.join(root, "other")), []);
      assert.deepStrictEqual(names(undefined), ["orders", "billing"]);
    } finally {
      fs.rmSync(root, { recursive: true, force: true });
    }
  });

  it("tells a restarted gateway from the one before it", () => {
    const [a] = parseAspireFile(file(entry));
    assert.ok(sameGateway(a, parseAspireFile(file(entry))[0]));
    assert.ok(!sameGateway(a, { ...a, containerId: container.replace("7", "8") }));
  });
});
