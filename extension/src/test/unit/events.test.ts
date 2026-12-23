import * as assert from "assert";
import * as http from "http";
import { EventStream, backoffDelay, sleep } from "../../core/events";
import { ServerSentEvent } from "../../core/sse";
import { serve, waitFor } from "./server";

describe("backoffDelay", () => {
  it("doubles from the initial delay up to the maximum", () => {
    const o = { initialMs: 500, maxMs: 10000 };
    assert.deepStrictEqual([0, 1, 2, 3, 4, 5, 10].map(a => backoffDelay(a, o)), [500, 1000, 2000, 4000, 8000, 10000, 10000]);
  });
});

describe("reconnect sleep", () => {
  it("removes the abort listener when the timer completes", async () => {
    const controller = new AbortController();
    const remove = controller.signal.removeEventListener.bind(controller.signal);
    let removed = false;
    controller.signal.removeEventListener = ((...args: Parameters<AbortSignal["removeEventListener"]>) => {
      if (args[0] === "abort") removed = true;
      remove(...args);
    }) as typeof controller.signal.removeEventListener;

    await sleep(0, controller.signal);
    assert.ok(removed);
  });

  it("resolves immediately when already aborted without registering a listener", async () => {
    const controller = new AbortController();
    controller.abort();
    let added = false;
    controller.signal.addEventListener = ((..._args: Parameters<AbortSignal["addEventListener"]>) => { added = true; }) as typeof controller.signal.addEventListener;

    await sleep(1000, controller.signal);
    assert.ok(!added);
  });

  it("removes the abort listener when the signal aborts", async () => {
    const controller = new AbortController();
    const remove = controller.signal.removeEventListener.bind(controller.signal);
    let removed = false;
    controller.signal.removeEventListener = ((...args: Parameters<AbortSignal["removeEventListener"]>) => {
      if (args[0] === "abort") removed = true;
      remove(...args);
    }) as typeof controller.signal.removeEventListener;

    const waiting = sleep(1000, controller.signal);
    controller.abort();
    await waiting;
    assert.ok(removed);
  });
});

describe("EventStream", () => {
  const fast = { initialMs: 20, maxMs: 80 };

  it("delivers events and sends the management key", async () => {
    let key: string | undefined;
    const s = await serve((req, res) => {
      key = req.headers["x-apimlocal-key"] as string;
      res.writeHead(200, { "Content-Type": "text/event-stream" });
      res.write(": ping\n\nevent: config\ndata: {\"generation\":3}\n\n");
    });
    const events: ServerSentEvent[] = [];
    const stream = new EventStream(s.url + "/_local/api/events", { "X-ApimLocal-Key": "k" }, { onEvent: e => events.push(e) }, fast);
    stream.start();
    try {
      await waitFor(() => events.length === 1);
      assert.strictEqual(events[0].event, "config");
      assert.strictEqual(key, "k");
    } finally {
      stream.close();
      await s.close();
    }
  });

  it("follows redirects for non-Aspire connections", async () => {
    let redirected = 0;
    const s = await serve((req, res) => {
      if (req.url === "/events") {
        res.writeHead(302, { Location: "/stream" });
        res.end();
        return;
      }
      redirected++;
      res.writeHead(200, { "Content-Type": "text/event-stream" });
      res.write("event: config\ndata: followed\n\n");
    });
    const events: ServerSentEvent[] = [];
    const stream = new EventStream(`${s.url}/events`, {}, { onEvent: e => events.push(e) }, fast);
    stream.start();
    try {
      await waitFor(() => events.length === 1);
      assert.strictEqual(events[0].data, "followed");
      assert.strictEqual(redirected, 1);
    } finally {
      stream.close();
      await s.close();
    }
  });

  it("rejects redirects for Aspire event streams", async () => {
    let redirected = 0;
    let followed = 0;
    const s = await serve((req, res) => {
      if (req.url === "/events") {
        redirected++;
        res.writeHead(302, { Location: "/stream" });
        res.end();
        return;
      }
      followed++;
      res.writeHead(200, { "Content-Type": "text/event-stream" });
      res.write("event: config\ndata: followed\n\n");
    });
    const events: ServerSentEvent[] = [];
    const states: boolean[] = [];
    const stream = new EventStream(`${s.url}/events`, {}, { onEvent: e => events.push(e), onConnection: c => states.push(c) }, fast, true);
    stream.start();
    try {
      await new Promise(resolve => setTimeout(resolve, 120));
      assert.ok(redirected > 0);
      assert.strictEqual(followed, 0);
      assert.deepStrictEqual(events, []);
      assert.deepStrictEqual(states, []);
    } finally {
      stream.close();
      await s.close();
    }
  });

  it("reconnects after the stream drops, and reports the connection state", async () => {
    let connections = 0;
    const s = await serve((_req, res) => {
      connections++;
      res.writeHead(200, { "Content-Type": "text/event-stream" });
      res.write(`event: request\ndata: ${connections}\n\n`);
      // Drop the first two connections right away; keep the third open.
      if (connections < 3) res.end();
    });
    const data: string[] = [];
    const states: boolean[] = [];
    const stream = new EventStream(s.url, {}, { onEvent: e => data.push(e.data), onConnection: c => states.push(c) }, fast);
    stream.start();
    try {
      await waitFor(() => data.length === 3);
      assert.deepStrictEqual(data, ["1", "2", "3"]);
      assert.deepStrictEqual(states, [true, false, true, false, true]);
      assert.ok(stream.isConnected);
    } finally {
      stream.close();
      await s.close();
    }
  });

  it("keeps retrying while the gateway is down, then connects", async () => {
    let up = false;
    const s = await serve((_req, res) => {
      if (!up) { res.writeHead(503); res.end(); return; }
      res.writeHead(200, { "Content-Type": "text/event-stream" });
      res.write("event: config\ndata: x\n\n");
    });
    const events: ServerSentEvent[] = [];
    const stream = new EventStream(s.url, {}, { onEvent: e => events.push(e) }, fast);
    stream.start();
    try {
      await new Promise(r => setTimeout(r, 150));
      assert.strictEqual(events.length, 0);
      up = true;
      await waitFor(() => events.length === 1, 3000);
    } finally {
      stream.close();
      await s.close();
    }
  });

  it("stops reconnecting once closed", async () => {
    let connections = 0;
    const s = await serve((_req: http.IncomingMessage, res: http.ServerResponse) => { connections++; res.writeHead(200); res.end(); });
    const stream = new EventStream(s.url, {}, { onEvent: () => undefined }, fast);
    stream.start();
    await waitFor(() => connections >= 1);
    stream.close();
    const after = connections;
    await new Promise(r => setTimeout(r, 200));
    assert.ok(connections <= after + 1, `${connections - after} connections after close`);
    await s.close();
  });
});
