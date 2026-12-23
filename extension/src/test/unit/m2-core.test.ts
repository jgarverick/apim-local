import * as assert from "assert";
import * as path from "path";
import { parseEffectivePolicy, parsePolicyUriPath, policyUriPath } from "../../core/effectivePolicy";
import { ApiInfo, operationPolicyCandidates, operationRequest, subscriptionsFor, templateParams } from "../../core/operations";
import { RequestSummary, StageSnapshot, matchesFilter, toCurl, toHttpFile } from "../../core/requests";
import { findLocations, mapDockerSettingsPath, mapPrefix, parseSourceRef, resolveSourceRef, samePath, scopeOf } from "../../core/sources";
import { PolicyToggleUpdates } from "../../core/toggleUpdates";

const api = (patch: Partial<ApiInfo> = {}): ApiInfo => ({
  id: "shop", name: "shop", displayName: "Shop API", route: "/shop", revision: "1", isCurrent: true, version: null,
  versioningScheme: "none", versionHeaderName: null, versionQueryName: null, subscriptionRequired: true,
  subscriptionKeyHeaderName: "Ocp-Apim-Subscription-Key", products: ["starter"], operations: [], ...patch,
});
const getOrder = { id: "get-order", name: "Get order", method: "GET", urlTemplate: "/orders/{orderId}" };

describe("sources", () => {
  it("parses source references, including folders with spaces", () => {
    assert.deepStrictEqual(parseSourceRef("policy fragments/require-jwt/policy.xml:2"), { file: "policy fragments/require-jwt/policy.xml", line: 2 });
    assert.deepStrictEqual(parseSourceRef("policy.xml:4:7"), { file: "policy.xml", line: 4 });
    assert.strictEqual(parseSourceRef("no line"), undefined);
    assert.strictEqual(parseSourceRef(null), undefined);
  });

  it("resolves references against the artifacts folder", () => {
    assert.deepStrictEqual(resolveSourceRef("apis/shop/policy.xml:7", "/ws/artifacts"), { file: path.join("/ws/artifacts", "apis", "shop", "policy.xml"), line: 7 });
  });

  it("maps container paths to the workspace", () => {
    assert.strictEqual(mapPrefix("/apim-local/generated/apis/shop.g.cs", "/apim-local/generated", "/ws/.apim-local/generated"), path.join("/ws/.apim-local/generated", "apis", "shop.g.cs"));
    assert.strictEqual(mapPrefix("/other/x.g.cs", "/apim-local/generated", "/ws/gen"), "/other/x.g.cs");
    assert.strictEqual(mapPrefix("/apim-local/generated-old/x", "/apim-local/generated", "/ws/gen"), "/apim-local/generated-old/x");
  });

  it("maps Docker settings paths to their resolved host files", () => {
    const gateway = { localSettings: "/settings/apim-local.yaml", overrides: "/settings/overrides.yaml" };
    const host = { localSettings: "/workspace/config/apim-local.yaml", overrides: "/workspace/config/overrides.yaml" };
    assert.strictEqual(mapDockerSettingsPath(gateway.localSettings, true, gateway, host), host.localSettings);
    assert.strictEqual(mapDockerSettingsPath(gateway.overrides, true, gateway, host), host.overrides);
    assert.strictEqual(mapDockerSettingsPath("/settings/other.yaml", true, gateway, host), "/settings/other.yaml");
    assert.strictEqual(mapDockerSettingsPath(gateway.localSettings, false, gateway, host), gateway.localSettings);
  });

  it("serializes policy updates and uses single-policy operations", async () => {
    const disabled = new Set<string>(["a"]);
    const reads: string[][] = [];
    const writes: [string, boolean][] = [];
    const client = {
      async toggles() {
        const state = [...disabled];
        reads.push(state);
        return state;
      },
      async setPolicyDisabled(name: string, off: boolean) {
        writes.push([name, off]);
        await new Promise(resolve => setTimeout(resolve, 5));
        if (off) disabled.add(name);
        else disabled.delete(name);
        return [...disabled];
      },
    };
    const updates = new PolicyToggleUpdates();
    const first = updates.update(client, [["a", true]]);
    const refresh = updates.read(client);
    const second = updates.update(client, [["b", false]]);
    await Promise.all([first, refresh, second]);
    assert.deepStrictEqual(reads, [[], [], ["b"]]);
    assert.deepStrictEqual(writes, [["a", false], ["b", true]]);
    assert.deepStrictEqual(await refresh, []);
    assert.deepStrictEqual([...disabled], ["b"]);
  });

  it("does not lose policy changes from independent toggle clients", async () => {
    const disabled = new Set<string>(["a"]);
    const client = {
      async toggles() { return [...disabled]; },
      async setPolicyDisabled(name: string, off: boolean) {
        await new Promise(resolve => setTimeout(resolve, 5));
        if (off) disabled.add(name);
        else disabled.delete(name);
        return [...disabled];
      },
    };

    await Promise.all([
      new PolicyToggleUpdates().update(client, [["b", false]]),
      new PolicyToggleUpdates().update(client, [["c", false]]),
    ]);

    assert.deepStrictEqual([...disabled].sort(), ["a", "b", "c"]);
  });

  it("compares paths ignoring case except on Linux", () => {
    assert.ok(samePath("C:\\Ws\\a.xml", "c:\\ws\\A.xml", "win32"));
    assert.ok(!samePath("/ws/a.xml", "/ws/A.xml", "linux"));
    assert.ok(samePath("/ws/x/", "/ws/x", "linux"));
  });

  it("classifies scopes", () => {
    assert.deepStrictEqual(
      ["policy.xml:4", "policy fragments/a/policy.xml:1", "products/starter/policy.xml:2", "apis/shop/policy.xml:6", "apis/shop/operations/get-order/policy.xml:9", "x.yaml:1", null].map(scopeOf),
      ["global", "fragment", "product", "api", "operation", "other", "other"]);
  });

  it("finds locations in error text and stack traces", () => {
    const text = "Compile error at apis/shop/operations/get-order/policy.xml:9.\n   at Line9(GatewayContext context) in /ws/.apim-local/generated/apis/shop/operations/get-order.g.cs:line 26";
    assert.deepStrictEqual(findLocations(text).map(l => [l.file, l.line]), [
      ["apis/shop/operations/get-order/policy.xml", 9],
      ["/ws/.apim-local/generated/apis/shop/operations/get-order.g.cs", 26],
    ]);
    assert.deepStrictEqual(findLocations("Fragment policy fragments/require-jwt/policy.xml:3 failed").map(l => l.file), ["policy fragments/require-jwt/policy.xml"]);
    assert.deepStrictEqual(findLocations("at C:\\ws\\gen\\a.g.cs:line 4").map(l => [l.file, l.line]), [["C:\\ws\\gen\\a.g.cs", 4]]);
  });
});

describe("effective policy", () => {
  it("strips the source attributes and keeps each line's source", () => {
    const doc = parseEffectivePolicy('<policies>\n  <inbound>\n    <set-header name="a" __source="apis/shop/policy.xml:7">\n      <value __source="apis/shop/policy.xml:8">@(&quot;x&quot;)</value>\n    </set-header>\n  </inbound>\n</policies>');
    assert.strictEqual(doc.text, '<policies>\n  <inbound>\n    <set-header name="a">\n      <value>@(&quot;x&quot;)</value>\n    </set-header>\n  </inbound>\n</policies>\n');
    assert.deepStrictEqual(doc.sources, [undefined, undefined, "apis/shop/policy.xml:7", "apis/shop/policy.xml:8", undefined, undefined, undefined]);
  });

  it("round-trips the virtual document path", () => {
    assert.deepStrictEqual(parsePolicyUriPath(policyUriPath("shop;rev=2", "get-order")), { api: "shop;rev=2", operation: "get-order" });
    assert.strictEqual(policyUriPath("shop", "get-order"), "/shop/get-order (effective).xml");
  });
});

describe("operations", () => {
  it("lists template parameters", () => {
    assert.deepStrictEqual(templateParams("/orders/{orderId}/items/{itemId}?expand={expand}"), ["orderId", "itemId", "expand"]);
  });

  it("builds the URL for the current revision", () => {
    assert.deepStrictEqual(operationRequest(api(), getOrder, { orderId: "42" }, "http://127.0.0.1:8080/"), { url: "http://127.0.0.1:8080/shop/orders/42", headers: {} });
  });

  it("keeps a revision's route as the gateway reports it", () => {
    const r = operationRequest(api({ id: "shop;rev=2", route: "/shop;rev=2", revision: "2", isCurrent: false }), getOrder, { orderId: "1" }, "http://h");
    assert.strictEqual(r.url, "http://h/shop;rev=2/orders/1");
  });

  it("adds the version for header- and query-versioned APIs", () => {
    assert.deepStrictEqual(operationRequest(api({ version: "v2", versioningScheme: "Header", versionHeaderName: "Api-Version" }), getOrder, { orderId: "1" }, "http://h").headers, { "Api-Version": "v2" });
    assert.strictEqual(operationRequest(api({ version: "2024-01-01", versioningScheme: "Query", versionQueryName: "api-version" }), getOrder, { orderId: "1" }, "http://h").url, "http://h/shop/orders/1?api-version=2024-01-01");
  });

  it("escapes parameter values", () => {
    assert.strictEqual(operationRequest(api(), getOrder, { orderId: "a b/c" }, "http://h").url, "http://h/shop/orders/a%20b%2Fc");
  });

  it("lists the subscriptions that cover an API", () => {
    const subs = [
      { name: "all", displayName: "", scope: "all", state: "active", key: "k1", secondaryKey: null },
      { name: "starter", displayName: "", scope: "products/starter", state: "active", key: "k2", secondaryKey: null },
      { name: "other", displayName: "", scope: "products/premium", state: "active", key: "k3", secondaryKey: null },
      { name: "api", displayName: "", scope: "apis/shop", state: "active", key: "k4", secondaryKey: null },
      { name: "off", displayName: "", scope: "all", state: "suspended", key: "k5", secondaryKey: null },
    ];
    assert.deepStrictEqual(subscriptionsFor(api(), subs).map(s => s.name), ["all", "starter", "api"]);
  });

  it("knows where an operation's policy file can be", () => {
    assert.ok(operationPolicyCandidates(api({ id: "shop;rev=2" }), getOrder).includes("apis/shop;rev=2/operations/get-order/policy.xml"));
  });
});

describe("requests", () => {
  const summary = (patch: Partial<RequestSummary>): RequestSummary => ({
    id: "1", timestamp: "", method: "GET", path: "/shop/orders/42", query: null, apiId: "shop", operationId: "get-order",
    productId: null, subscription: "local-dev", status: 200, elapsedMs: 1, outcome: null, ...patch,
  });

  it("filters by status class and text", () => {
    assert.ok(matchesFilter(summary({}), "2xx get-order"));
    assert.ok(!matchesFilter(summary({}), "4xx"));
    assert.ok(matchesFilter(summary({ status: 404 }), "404 orders"));
    assert.ok(matchesFilter(summary({}), ""));
  });

  const stage: StageSnapshot = {
    method: "POST", url: "http://localhost:8080/shop/orders?x=1", status: null,
    headers: [["Host", "localhost:8080"], ["Content-Type", "application/json"], ["Content-Length", "11"], ["X-Note", "it's"]],
    body: '{"sku":"A"}', bodySize: 11, bodyTruncated: false, bodyBinary: false,
  };

  it("copies a request as curl, pointed at the gateway", () => {
    assert.strictEqual(toCurl(stage, "http://127.0.0.1:9000"), [
      "curl -X POST 'http://127.0.0.1:9000/shop/orders?x=1'",
      "-H 'Content-Type: application/json'",
      "-H 'X-Note: it'\\''s'",
      "--data-raw '{\"sku\":\"A\"}'",
    ].join(" \\\n  "));
  });

  it("copies a request as a .http request", () => {
    assert.strictEqual(toHttpFile(stage, "http://h"), 'POST http://h/shop/orders?x=1\nContent-Type: application/json\nX-Note: it\'s\n\n{"sku":"A"}\n');
  });

  it("leaves out bodies that the gateway truncated", () => {
    assert.ok(!toCurl({ ...stage, bodyTruncated: true }, "http://h").includes("--data-raw"));
  });
});
