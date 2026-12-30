import * as assert from "assert";
import { operationsToHttpFile, variableName } from "../../core/httpExport";
import { ApiInfo } from "../../core/operations";
import { toHttpFile } from "../../core/requests";
import { parseHttpFile } from "../httpText";

const shop: ApiInfo = {
  id: "shop", name: "shop", displayName: "Shop API", route: "shop", revision: "1", isCurrent: true, version: null,
  versioningScheme: null, versionHeaderName: null, versionQueryName: null, subscriptionRequired: true,
  subscriptionKeyHeaderName: null, products: [],
  operations: [
    { id: "get-order", name: "Get order", method: "GET", urlTemplate: "/orders/{orderId}" },
    { id: "create-order", name: "Create order", method: "POST", urlTemplate: "/orders" },
    { id: "search", name: "Search", method: "GET", urlTemplate: "/orders/search?status={status}&sort=date" },
  ],
};
const header = (r: { headers: [string, string][] }, name: string) => r.headers.find(([k]) => k.toLowerCase() === name.toLowerCase())?.[1];

describe("operationsToHttpFile", () => {
  const file = operationsToHttpFile(shop, shop.operations, {
    baseUrl: "http://127.0.0.1:8080/", key: "local-dev-key", token: "abc.def.ghi", params: { orderId: "42" }, now: new Date("2026-12-10T00:00:00Z"),
  });
  const requests = parseHttpFile(file);

  it("writes one request per operation, with variables at the top", () => {
    assert.strictEqual(requests.length, 3);
    assert.match(file, /^# Shop API: requests through APIM Local, exported 2026-12-10\./);
    assert.match(file, /^@baseUrl = http:\/\/127\.0\.0\.1:8080$/m);
    assert.match(file, /^@orderId = 42$/m);
    assert.match(file, /^@status = 1$/m, "a parameter with no remembered value gets 1");
    assert.match(file, /^GET \{\{baseUrl\}\}\/shop\/orders\/\{\{orderId\}\}$/m);
  });

  it("resolves to the operation's URL, key, and token", () => {
    assert.strictEqual(requests[0].url, "http://127.0.0.1:8080/shop/orders/42");
    assert.strictEqual(header(requests[0], "Ocp-Apim-Subscription-Key"), "local-dev-key");
    assert.strictEqual(header(requests[0], "Authorization"), "Bearer abc.def.ghi");
  });

  it("fills query template parameters and keeps fixed ones", () => {
    assert.strictEqual(requests[2].url, "http://127.0.0.1:8080/shop/orders/search?status=1&sort=date");
  });

  it("gives bodies to methods that take one", () => {
    assert.strictEqual(requests[1].method, "POST");
    assert.strictEqual(header(requests[1], "Content-Type"), "application/json");
    assert.strictEqual(requests[1].body, "{}");
    assert.strictEqual(requests[0].body, undefined);
  });

  it("leaves out the key and token when there are none", () => {
    const bare = parseHttpFile(operationsToHttpFile(shop, shop.operations.slice(0, 1), { baseUrl: "http://localhost:8080" }));
    assert.deepStrictEqual(bare[0].headers, []);
  });

  it("uses a revision's route, the version header, and the API's key header", () => {
    const rev: ApiInfo = { ...shop, id: "shop;rev=2", route: "shop", revision: "2", isCurrent: false, version: "v2",
      versioningScheme: "Header", versionHeaderName: "api-version", subscriptionKeyHeaderName: "x-key" };
    const [r] = parseHttpFile(operationsToHttpFile(rev, rev.operations.slice(0, 1), { baseUrl: "http://localhost:8080", key: "k", params: { orderId: "7" } }));
    assert.strictEqual(r.url, "http://localhost:8080/shop;rev=2/orders/7");
    assert.strictEqual(header(r, "api-version"), "v2");
    assert.strictEqual(header(r, "x-key"), "k");
  });

  it("puts a query-versioned API's version in the query string", () => {
    const q: ApiInfo = { ...shop, version: "2024-01-01", versioningScheme: "Query", versionQueryName: "api-version" };
    const [r] = parseHttpFile(operationsToHttpFile(q, q.operations.slice(0, 1), { baseUrl: "http://localhost:8080", params: { orderId: "7" } }));
    assert.strictEqual(r.url, "http://localhost:8080/shop/orders/7?api-version=2024-01-01");
  });

  it("makes parameter names into valid variable names", () => {
    assert.strictEqual(variableName("order-id"), "order_id");
    assert.strictEqual(variableName("1st"), "p_1st");
  });

  it("keeps parameters whose names normalize alike apart", () => {
    const api: ApiInfo = { ...shop, operations: [
      { id: "a", name: "A", method: "GET", urlTemplate: "/orders/{order-id}" },
      { id: "b", name: "B", method: "GET", urlTemplate: "/orders/{order_id}" },
    ] };
    const text = operationsToHttpFile(api, api.operations, { baseUrl: "http://localhost:8080", params: { "order-id": "7", order_id: "9" } });
    const [a, b] = parseHttpFile(text);
    assert.match(text, /^@order_id = 7$/m);
    assert.match(text, /^@order_id_2 = 9$/m);
    assert.strictEqual(a.url, "http://localhost:8080/shop/orders/7");
    assert.strictEqual(b.url, "http://localhost:8080/shop/orders/9");
  });

  it("does not redeclare the file's built-in variables", () => {
    const api: ApiInfo = { ...shop, operations: [
      { id: "a", name: "A", method: "GET", urlTemplate: "/orders/{baseUrl}/{token}" },
    ] };
    const text = operationsToHttpFile(api, api.operations, { baseUrl: "http://localhost:8080", token: "t", params: { baseUrl: "x", token: "y" } });
    const [r] = parseHttpFile(text);
    assert.match(text, /^@baseUrl = http:\/\/localhost:8080$/m);
    assert.match(text, /^@baseUrl_2 = x$/m);
    assert.match(text, /^@token = t$/m);
    assert.match(text, /^@token_2 = y$/m);
    assert.strictEqual(r.url, "http://localhost:8080/shop/orders/x/y");
  });
});

describe("parseHttpFile with Copy as .http", () => {
  it("reads back a recorded request", () => {
    const text = toHttpFile({ method: "POST", url: "http://gateway/shop/orders?x=1", headers: [["Content-Type", "application/json"], ["Host", "gateway"]], body: '{"sku":"A"}' } as never, "http://127.0.0.1:9000");
    const [r] = parseHttpFile(text);
    assert.strictEqual(r.method, "POST");
    assert.strictEqual(r.url, "http://127.0.0.1:9000/shop/orders?x=1");
    assert.strictEqual(r.body, '{"sku":"A"}');
  });
});
