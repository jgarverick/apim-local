import * as assert from "assert";
import { escapeCssAttributeValue } from "../ui/selector";

describe("UI selector escaping", () => {
  it("escapes every backslash and apostrophe in CSS attribute values", () => {
    const value = String.raw`a\b'c\\d'e`;
    assert.strictEqual(escapeCssAttributeValue(value), String.raw`a\\b\'c\\\\d\'e`);
  });
});
