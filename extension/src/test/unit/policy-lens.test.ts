import * as assert from "assert";
import { ApiInfo, hasPolicyExpression, operationForPolicyFile, operationPolicyCandidates } from "../../core/operations";

const api = (id: string, name: string, revision: string, ops: string[]): ApiInfo => ({
  id, name, displayName: "Shop API", route: "shop", revision, isCurrent: revision === "1", version: null, versioningScheme: null,
  versionHeaderName: null, versionQueryName: null, subscriptionRequired: true, subscriptionKeyHeaderName: null, products: [],
  operations: ops.map(o => ({ id: o, name: o, method: "GET", urlTemplate: `/${o}` })),
});
const apis = [api("shop", "shop", "1", ["get-order", "list-products"]), api("shop;rev=2", "shop;rev=2", "2", ["get-order"])];

describe("operationForPolicyFile", () => {
  it("finds the operation for its policy file", () => {
    const m = operationForPolicyFile("apis/shop/operations/get-order/policy.xml", apis);
    assert.strictEqual(m?.api.revision, "1");
    assert.strictEqual(m?.op.id, "get-order");
  });

  it("tells revisions apart by folder", () => {
    assert.strictEqual(operationForPolicyFile("apis/shop;rev=2/operations/get-order/policy.xml", apis)?.api.revision, "2");
  });

  it("accepts Windows separators", () => {
    assert.strictEqual(operationForPolicyFile("apis\\shop\\operations\\list-products\\policy.xml", apis)?.op.id, "list-products");
  });

  it("ignores API, product, and fragment policies, and unknown operations", () => {
    for (const rel of ["apis/shop/policy.xml", "products/starter/policy.xml", "policy fragments/require-jwt/policy.xml",
      "apis/shop/operations/delete-order/policy.xml", "apis/other/operations/get-order/policy.xml"]) {
      assert.strictEqual(operationForPolicyFile(rel, apis), undefined, rel);
    }
  });

  it("reverses operationPolicyCandidates", () => {
    for (const a of apis) {for (const op of a.operations) {
      for (const rel of operationPolicyCandidates(a, op)) assert.strictEqual(operationForPolicyFile(rel, apis)?.op, op, rel);
    }}
  });
});

describe("hasPolicyExpression", () => {
  it("finds inline expressions and statement blocks", () => {
    assert.ok(hasPolicyExpression('<set-variable name="x" value="@(1)" />'));
    assert.ok(hasPolicyExpression("<set-body>@{ return \"\"; }</set-body>"));
    assert.ok(!hasPolicyExpression('<set-header name="x"><value>me@example.com</value></set-header>'));
  });
});
