import * as assert from "assert";
import { SseParser } from "../../core/sse";

describe("SseParser", () => {
  it("parses named events", () => {
    const p = new SseParser();
    const events = p.feed('event: config\ndata: {"generation":2}\n\nevent: request\ndata: {"id":"a"}\n\n');
    assert.deepStrictEqual(events.map(e => [e.event, e.data]), [["config", '{"generation":2}'], ["request", '{"id":"a"}']]);
  });

  it("defaults the event name to message", () => {
    assert.strictEqual(new SseParser().feed("data: x\n\n")[0].event, "message");
  });

  it("joins multi-line data with newlines", () => {
    assert.strictEqual(new SseParser().feed("data: a\ndata: b\n\n")[0].data, "a\nb");
  });

  it("ignores comments such as the gateway's keep-alive pings", () => {
    assert.deepStrictEqual(new SseParser().feed(": ping\n\n: ping\n\n"), []);
  });

  it("handles events split across chunks at any point", () => {
    const text = 'event: config\r\ndata: {"a":1}\r\n\r\nevent: request\ndata: 2\n\n';
    for (let split = 1; split < text.length; split++) {
      const p = new SseParser();
      const events = [...p.feed(text.slice(0, split)), ...p.feed(text.slice(split))];
      assert.deepStrictEqual(events.map(e => e.event), ["config", "request"], `split at ${split}`);
      assert.strictEqual(events[0].data, '{"a":1}');
    }
  });

  it("treats a lone CR as a line ending", () => {
    const p = new SseParser();
    assert.deepStrictEqual(p.feed("data: x\r\rdata: y\r").map(e => e.data), ["x"]);
    // A CR at the end of a chunk may be half of a CRLF, so the parser waits for the next chunk.
    assert.deepStrictEqual(p.feed("\r\n").map(e => e.data), ["y"]);
  });

  it("keeps only one leading space of a value", () => {
    assert.strictEqual(new SseParser().feed("data:  two\n\n")[0].data, " two");
  });

  it("reads retry and id fields", () => {
    const [e] = new SseParser().feed("id: 7\nretry: 1500\ndata: x\n\n");
    assert.strictEqual(e.id, "7");
    assert.strictEqual(e.retry, 1500);
  });
});
