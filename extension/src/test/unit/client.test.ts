import * as assert from "assert";
import { GatewayClient, GatewayHttpError, errorCount } from "../../core/client";
import { probe } from "../../core/detect";
import { EventStream } from "../../core/events";
import { freePort, serve } from "./server";

describe("GatewayClient", () => {
  it("sends the management key and parses JSON", async () => {
    const s = await serve((req, res) => {
      res.writeHead(req.headers["x-apimlocal-key"] === "k" ? 200 : 401, { "Content-Type": "application/json" });
      res.end(JSON.stringify({ name: "apim-local", apiVersion: 1 }));
    });
    try {
      const info = await new GatewayClient(s.url + "/", "k").info();
      assert.strictEqual(info.apiVersion, 1);
    } finally {
      await s.close();
    }
  });

  it("reports a missing or wrong key as needsKey", async () => {
    const s = await serve((_req, res) => { res.writeHead(401); res.end('{"statusCode":401,"message":"This gateway requires a management key."}'); });
    try {
      await assert.rejects(new GatewayClient(s.url).config(), (err: unknown) => err instanceof GatewayHttpError && err.needsKey && /management key/.test(err.message));
    } finally {
      await s.close();
    }
  });

  it("explains an unreachable gateway", async () => {
    const url = `http://127.0.0.1:${await freePort()}`;
    await assert.rejects(new GatewayClient(url).health(), (err: unknown) => err instanceof Error && err.message.startsWith(`Couldn't reach the gateway at ${url} (`));
  });

  it("returns the page path for a UI session", async () => {
    const s = await serve((req, res) => {
      assert.strictEqual(req.method, "POST");
      res.end(JSON.stringify({ session: "abc", path: "/_local/ui?session=abc" }));
    });
    try {
      assert.strictEqual(await new GatewayClient(s.url, "k").uiSession(), "/_local/ui?session=abc");
    } finally {
      await s.close();
    }
  });
});

describe("errorCount", () => {
  it("counts error diagnostics, not warnings", () => {
    assert.strictEqual(errorCount({ errors: ["a"], diagnostics: [
      { severity: "error", code: "xml-invalid", message: "" },
      { severity: "warning", code: "policy", message: "" },
      { severity: "error", code: "fragment", message: "" },
    ] }), 2);
  });

  it("falls back to the error list from older gateways", () => {
    assert.strictEqual(errorCount({ errors: ["a", "b"] }), 2);
  });
});

describe("probe", () => {
  it("recognizes an apim-local gateway", async () => {
    const s = await serve((_req, res) => res.end(JSON.stringify({ name: "apim-local", version: "0.1.0", processId: 9 })));
    try {
      const p = await probe(s.url);
      assert.strictEqual(p.kind, "gateway");
      assert.strictEqual(p.kind === "gateway" && p.info.processId, 9);
    } finally {
      await s.close();
    }
  });

  it("recognizes a gateway that wants a key", async () => {
    const s = await serve((_req, res) => { res.writeHead(401); res.end('{"message":"This gateway requires a management key."}'); });
    try {
      assert.strictEqual((await probe(s.url)).kind, "needs-key");
    } finally {
      await s.close();
    }
  });

  it("reports another server on the port", async () => {
    const s = await serve((_req, res) => { res.writeHead(404); res.end("Not found"); });
    try {
      assert.deepStrictEqual(await probe(s.url), { kind: "other", status: 404 });
    } finally {
      await s.close();
    }
  });

  it("reports a free port", async () => {
    assert.deepStrictEqual(await probe(`http://127.0.0.1:${await freePort()}`), { kind: "none" });
  });
});

describe("redirects", () => {
  it("are refused, so the key never goes to another address", async () => {
    const received: (string | string[] | undefined)[] = [];
    const other = await serve((req, res) => { received.push(req.headers["x-apimlocal-key"]); res.end("{}"); });
    const s = await serve((req, res) => { res.writeHead(307, { Location: other.url + req.url }); res.end(); });
    const stream = new EventStream(s.url + "/_local/api/events", { "X-ApimLocal-Key": "secret" }, { onEvent: () => undefined });
    try {
      assert.strictEqual((await probe(s.url, "secret")).kind, "other");
      await assert.rejects(new GatewayClient(s.url, "secret").info(), /Couldn't reach the gateway/);
      stream.start();
      await new Promise(r => setTimeout(r, 200));
      assert.deepStrictEqual(received, []);
    } finally {
      stream.close();
      await s.close();
      await other.close();
    }
  });
});
