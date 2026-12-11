import * as assert from "assert";
import { expand, loadSnippets } from "../snippetText";

describe("policy snippets", () => {
  const snippets = loadSnippets();

  it("covers the statements the acceptance criteria name", () => {
    for (const name of ["set-header", "choose", "validate-jwt", "rate-limit-by-key"]) assert.ok(snippets[name], name);
  });

  it("each answers to its statement name and to an apim- prefix", () => {
    for (const [name, s] of Object.entries(snippets)) {
      assert.deepStrictEqual(s.prefix, [name, `apim-${name}`], name);
      assert.ok(s.description.length > 10, `${name} has a description`);
    }
  });

  it("each inserts its own statement and ends at a final tab stop", () => {
    for (const [name, s] of Object.entries(snippets)) {
      assert.ok(expand(s.body).trimStart().startsWith(`<${name}`), `${name} starts with <${name}`);
      assert.ok(s.body.join("\n").includes("$0"), `${name} has $0`);
    }
  });

  it("expands placeholders, choices, tab stops, and escapes", () => {
    assert.strictEqual(
      expand(['<a x="${1:one}" y="${2|left,right|}">$3${4:{{key\\}\\}}</a>$0']),
      '<a x="one" y="left">{{key}}</a>');
  });
});
