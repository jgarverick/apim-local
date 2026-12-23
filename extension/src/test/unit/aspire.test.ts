import * as assert from "assert";
import { isLoopback, parseAspireFile, sameGateway } from "../../core/aspire";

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
    for (const url of ["http://localhost:1", "https://127.0.0.1:2", "http://[::1]:3", "http://apim.dev.localhost:4"]) assert.ok(isLoopback(url), url);
    for (const url of ["http://example.com", "http://127.0.0.1.example.com", "http://localhost.example.com", "file:///etc/passwd", "nope"]) assert.ok(!isLoopback(url), url);
    assert.deepStrictEqual(parseAspireFile(file({ ...entry, url: "http://example.com" })), []);
  });

  it("drops a container ID that isn't an ID, because it goes on a command line", () => {
    assert.strictEqual(parseAspireFile(file({ ...entry, containerId: "--privileged" }))[0].containerId, undefined);
  });

  it("tells a restarted gateway from the one before it", () => {
    const [a] = parseAspireFile(file(entry));
    assert.ok(sameGateway(a, parseAspireFile(file(entry))[0]));
    assert.ok(!sameGateway(a, { ...a, containerId: container.replace("7", "8") }));
  });
});
