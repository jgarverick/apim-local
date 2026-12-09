import * as assert from "assert";
import { SUPPORTED_API_VERSIONS, checkApiVersion } from "../../core/version";

describe("checkApiVersion", () => {
  it("accepts the supported version", () => {
    assert.deepStrictEqual(checkApiVersion(SUPPORTED_API_VERSIONS.min, "0.1.0+abc"), { ok: true });
  });

  it("asks for a newer extension when the gateway is newer", () => {
    const r = checkApiVersion(SUPPORTED_API_VERSIONS.max + 1, "2.0.0");
    assert.strictEqual(r.ok, false);
    assert.match(!r.ok ? r.message : "", /Update the APIM Local extension/);
    assert.match(!r.ok ? r.message : "", /apim-local 2\.0\.0/);
  });

  it("asks for a newer gateway when the gateway is older", () => {
    const r = checkApiVersion(0);
    assert.strictEqual(r.ok, false);
    assert.match(!r.ok ? r.message : "", /Update the gateway/);
  });

  it("explains a gateway without a version", () => {
    const r = checkApiVersion(undefined);
    assert.strictEqual(r.ok, false);
    assert.match(!r.ok ? r.message : "", /doesn't report a management API version/);
  });

  it("drops the build metadata from the gateway version", () => {
    const r = checkApiVersion(99, "0.3.0+04e17de");
    assert.ok(!r.ok && r.message.includes("apim-local 0.3.0 ") && !r.message.includes("04e17de"));
  });
});
