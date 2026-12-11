import * as assert from "assert";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import * as vscode from "vscode";

/** A token from VS Code's internal tokenizer: its text and its space-separated TextMate scopes. */
interface Token { c: string; t: string }

const POLICY = [
  "<policies>",
  "  <inbound>",
  '    <set-variable name="orderId" value="@(context.Request.MatchedParameters["orderId"])" />',
  '    <set-header name="x-order" exists-action="override"><value>@((string)context.Variables["orderId"])</value></set-header>',
  "    <set-body>@{",
  "      var echo = context.Response.Body.As<JObject>();",
  "      return echo.ToString();",
  "    }</set-body>",
  '    <set-variable name="greeting" value="@(&quot;hello &quot; + 1)" />',
  "  </inbound>",
  "</policies>",
  "",
].join("\n");

suite("Policy authoring", function () {
  this.timeout(60000);
  let tokens: Token[];

  suiteSetup(async () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-authoring-"));
    const file = path.join(dir, "policy.xml");
    fs.writeFileSync(file, POLICY);
    const doc = await vscode.workspace.openTextDocument(file);
    await vscode.window.showTextDocument(doc);
    // The same command VS Code's own colorization tests use.
    tokens = await vscode.commands.executeCommand<Token[]>("_workbench.captureSyntaxTokens", doc.uri);
    assert.ok(tokens?.length, "VS Code returned the file's tokens.");
  });

  suiteTeardown(() => vscode.commands.executeCommand("workbench.action.closeAllEditors"));

  /** The scopes of the nth token whose text, trimmed, is `text`. */
  function scopes(text: string, nth = 0): string {
    const matches = tokens.filter(t => t.c.trim() === text);
    assert.ok(matches[nth], `Expected a token "${text}" (#${nth}). Tokens: ${tokens.map(t => t.c).join("|")}`);
    return matches[nth].t;
  }

  test("an attribute expression highlights as C#, quotes included", () => {
    assert.match(scopes("MatchedParameters"), /meta\.embedded\.policy-expression\.inline\.cs/);
    assert.match(scopes("MatchedParameters"), /source\.cs/);
    assert.match(scopes("orderId", 1), /string\.quoted\.double\.cs/);
    assert.match(scopes("@", 0), /keyword\.operator\.policy-expression\.cs/);
  });

  /** The token right after the first one whose scopes match `scope`. */
  function after(scope: RegExp): Token {
    const i = tokens.findIndex(t => scope.test(t.t));
    assert.ok(i >= 0 && tokens[i + 1], `Expected a token with ${scope}.`);
    return tokens[i + 1];
  }

  test("the XML after an attribute expression is still XML", () => {
    // The expression's ) is followed by the attribute's closing quote, so its inner quotes didn't end it.
    const quote = after(/meta\.embedded\.policy-expression\.inline\.cs.*punctuation\.parenthesis\.close\.cs|punctuation\.parenthesis\.close\.cs.*meta\.embedded\.policy-expression\.inline\.cs/);
    assert.strictEqual(quote.c, '"');
    assert.match(quote.t, /punctuation\.definition\.string\.end\.xml/);
    assert.doesNotMatch(scopes("/>"), /source\.cs/);
    assert.match(scopes("set-header"), /entity\.name\.tag/);
  });

  test("a statement block highlights as C# across lines, generics included", () => {
    assert.match(scopes("var"), /source\.cs/);
    assert.match(scopes("var"), /meta\.embedded\.policy-expression\.block\.cs/);
    assert.match(scopes("return"), /keyword\.control\.flow\.return\.cs/);
    assert.match(scopes("JObject"), /source\.cs/);
    assert.doesNotMatch(scopes("JObject"), /entity\.name\.tag/);
  });

  test("the element after a statement block is XML again", () => {
    // The block's } ends the C#, and </set-body> follows as a tag.
    const next = after(/punctuation\.curlybrace\.close\.cs.*meta\.embedded\.policy-expression\.block\.cs|meta\.embedded\.policy-expression\.block\.cs.*punctuation\.curlybrace\.close\.cs/);
    assert.match(next.t, /punctuation\.definition\.tag\.xml/);
    assert.doesNotMatch(next.t, /source\.cs/);
    assert.match(scopes("set-body", 1), /entity\.name\.tag/);
  });

  test("escaped quotes in an expression are XML entities", () => {
    assert.match(scopes("&quot;"), /constant\.character\.entity\.xml/);
    assert.match(scopes("+"), /source\.cs/);
  });
});
