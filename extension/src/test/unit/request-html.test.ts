import * as assert from "assert";
import { headerChanges, linkify, renderRequestDetail } from "../../core/requestHtml";
import { RequestDetail } from "../../core/requests";

describe("request detail rendering", () => {
  it("marks headers that policies added, changed, or removed", () => {
    const rows = headerChanges([["Accept", "*/*"], ["x-user-id", "josh"], ["Authorization", "Bearer b"]], [["Accept", "*/*"], ["Authorization", "Bearer a"], ["Cookie", "c"]]);
    assert.deepStrictEqual(rows.map(r => [r.name, r.change]), [["Accept", ""], ["x-user-id", "added"], ["Authorization", "changed"], ["Cookie", "removed"]]);
  });

  it("marks nothing on the first stage", () => {
    assert.deepStrictEqual(headerChanges([["A", "1"]], undefined).map(r => r.change), [""]);
  });

  it("escapes text and links file locations", () => {
    assert.strictEqual(linkify("<b> at apis/x/policy.xml:3"), '&lt;b&gt; at <a href="#" data-file="apis/x/policy.xml" data-line="3">apis/x/policy.xml:3</a>');
  });

  it("renders the gateway's error object with a link to its source", () => {
    const html = renderRequestDetail({
      id: "1", timestamp: "2026-12-10T01:00:00Z", method: "GET", path: "/x", query: null, apiId: null, operationId: null, productId: null,
      subscription: null, status: 502, elapsedMs: 1, outcome: null, steps: [], backend: [], clientRequest: null, clientResponse: null,
      error: { source: "policy.xml:21", reason: "BackendConnectionFailure", message: "Connection refused <localhost:8080>", section: "backend" },
    });
    assert.match(html, /Error: BackendConnectionFailure/);
    assert.match(html, /in backend at <a href="#" class="src scope-global" data-ref="policy.xml:21">/);
    assert.ok(html.includes("Connection refused &lt;localhost:8080&gt;"));
  });

  it("renders the trace with source links and all stages", () => {
    const stage = (patch: object) => ({ method: null, url: null, status: null, headers: [], body: null, bodySize: 0, bodyTruncated: false, bodyBinary: false, ...patch });
    const detail: RequestDetail = {
      id: "1", timestamp: "2026-12-10T01:00:00Z", method: "GET", path: "/shop/orders/42", query: null, apiId: "shop", operationId: "get-order",
      productId: null, subscription: "local-dev", status: 200, elapsedMs: 3, outcome: null, error: null,
      steps: [{ index: 0, depth: 0, section: "inbound", policy: "set-header", source: "apis/shop/policy.xml:7", startMs: 0, durationMs: 0.1, status: "ok", note: null }],
      clientRequest: stage({ method: "GET", url: "http://h/shop/orders/42", headers: [["Accept", "*/*"]] }),
      backend: [{ request: stage({ method: "GET", url: "http://b/orders/42", headers: [["Accept", "*/*"], ["x-user-id", "j"]] }), response: stage({ status: 200, body: '{"a":1}' }) }],
      clientResponse: stage({ status: 200, body: "<x>" }),
    };
    const html = renderRequestDetail(detail);
    assert.match(html, /data-ref="apis\/shop\/policy.xml:7"/);
    for (const title of ["Client request", "Backend request", "Backend response", "Client response"]) assert.ok(html.includes(`<h3>${title}</h3>`), title);
    assert.match(html, /<tr class="added"><td>x-user-id/);
    assert.ok(html.includes('{\n  &quot;a&quot;: 1\n}'), "pretty-prints JSON bodies");
    assert.ok(html.includes("&lt;x&gt;"), "escapes bodies");
  });
});
