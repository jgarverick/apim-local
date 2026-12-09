import * as assert from "assert";
import { LineSplitter, RecentLines, parseReadyLine } from "../../core/ready";

describe("parseReadyLine", () => {
  it("reads the gateway's ready line", () => {
    const info = parseReadyLine('APIM-LOCAL-READY {"url":"http://127.0.0.1:45061","urls":["http://127.0.0.1:45061"],"pid":3038,"apiVersion":1,"configLoaded":true}');
    assert.deepStrictEqual(info, { url: "http://127.0.0.1:45061", urls: ["http://127.0.0.1:45061"], pid: 3038, apiVersion: 1, configLoaded: true });
  });

  it("finds the ready line after a log prefix, such as docker compose adds", () => {
    assert.strictEqual(parseReadyLine('apim-local-1  | APIM-LOCAL-READY {"url":"http://[::]:8080"}')?.url, "http://[::]:8080");
  });

  it("ignores other lines and malformed JSON", () => {
    assert.strictEqual(parseReadyLine("info: Now listening on: http://127.0.0.1:8080"), undefined);
    assert.strictEqual(parseReadyLine("APIM-LOCAL-READY {not json"), undefined);
    assert.strictEqual(parseReadyLine('APIM-LOCAL-READY {"pid":1}'), undefined);
  });
});

describe("LineSplitter", () => {
  it("returns whole lines and keeps the partial one", () => {
    const s = new LineSplitter();
    assert.deepStrictEqual(s.push("one\r\ntw"), ["one"]);
    assert.deepStrictEqual(s.push("o\nthree"), ["two"]);
    assert.deepStrictEqual(s.flush(), ["three"]);
    assert.deepStrictEqual(s.flush(), []);
  });
});

describe("RecentLines", () => {
  it("keeps the newest lines", () => {
    const r = new RecentLines(2);
    ["a", "b", "c"].forEach(l => r.add(l));
    assert.deepStrictEqual(r.get(), ["b", "c"]);
  });
});
