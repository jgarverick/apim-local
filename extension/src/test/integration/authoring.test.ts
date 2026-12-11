import * as assert from "assert";
import { ChildProcess, spawn } from "child_process";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import * as vscode from "vscode";
import type { Status } from "../../controller";
import { GatewayClient } from "../../core/client";
import type { ApimLocalApi } from "../../extension";
import { parseReadyLine } from "../../core/ready";
import { expand, loadSnippets } from "../snippetText";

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

suite("Policy snippets in the gateway", function () {
  this.timeout(120000);
  let gateway: ChildProcess | undefined;
  let client: GatewayClient;
  let artifacts: string;

  suiteSetup(async () => {
    assert.ok(process.env.APIM_LOCAL_GATEWAY, "Set APIM_LOCAL_GATEWAY to the built ApimLocal.Gateway.dll.");
    const repo = vscode.Uri.joinPath(vscode.workspace.workspaceFolders![0].uri, "../../..").fsPath;
    artifacts = fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-snippets-"));
    fs.cpSync(path.join(repo, "config"), artifacts, { recursive: true });

    // Every statement snippet, with its defaults, in one operation's inbound section; forward-request
    // belongs in backend. The policies snippet is another operation's whole policy.
    const snippets = loadSnippets();
    const statements = Object.keys(snippets).filter(n => n !== "policies" && n !== "forward-request");
    const indent = (text: string) => text.split("\n").map(l => "    " + l).join("\n");
    const operations = path.join(artifacts, "apis", "shop", "operations");
    fs.writeFileSync(path.join(operations, "get-order", "policy.xml"), [
      "<policies>",
      "  <inbound>",
      "    <base />",
      ...statements.map(n => indent(expand(snippets[n].body))),
      "  </inbound>",
      "  <backend>",
      indent(expand(snippets["forward-request"].body)),
      "  </backend>",
      "  <outbound>",
      "    <base />",
      "  </outbound>",
      "  <on-error>",
      "    <base />",
      "  </on-error>",
      "</policies>",
      "",
    ].join("\n"));
    fs.writeFileSync(path.join(operations, "list-products", "policy.xml"), expand(snippets.policies.body) + "\n");

    gateway = spawn("dotnet", [process.env.APIM_LOCAL_GATEWAY!, "--port", "0", "--artifacts", artifacts,
      "--settings", path.join(repo, "apim-local.yaml")], { stdio: ["ignore", "pipe", "inherit"] });
    const url = await new Promise<string>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error("The gateway didn't start.")), 60000);
      let buffer = "";
      gateway!.stdout!.on("data", d => {
        buffer += d;
        for (const line of buffer.split("\n")) {
          const info = parseReadyLine(line);
          if (info) { clearTimeout(timer); resolve(info.url); }
        }
      });
    });
    client = new GatewayClient(url);
  });

  suiteTeardown(() => {
    gateway?.kill();
    if (artifacts) fs.rmSync(artifacts, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 });
  });

  test("every snippet loads with no errors or warnings", async () => {
    const config = await client.config();
    const ours = (config.diagnostics ?? []).filter(d => /get-order|list-products/.test(`${d.file ?? ""} ${d.path ?? ""}`));
    assert.deepStrictEqual(config.errors, [], "The configuration loads.");
    assert.deepStrictEqual(ours.map(d => `${d.severity}: ${d.message}`), []);
    assert.ok((config.policyNames ?? []).includes("rate-limit-by-key"), "The gateway read the snippets' statements.");
  });
});

suite("Policy CodeLens", function () {
  this.timeout(120000);
  let api: ApimLocalApi;
  let operations: string;

  const titles = async (file: string) => {
    const uri = vscode.Uri.file(file);
    await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(uri));
    const lenses = await vscode.commands.executeCommand<vscode.CodeLens[]>("vscode.executeCodeLensProvider", uri, 10);
    return lenses.filter(l => l.command?.command.startsWith("apimLocal.")).map(l => l.command!.title);
  };
  const waitFor = (status: Status) => new Promise<void>((resolve, reject) => {
    if (api.controller.current.status === status) return resolve();
    const timer = setTimeout(() => { sub.dispose(); reject(new Error(`The gateway didn't reach ${status}.`)); }, 90000);
    const sub = api.controller.onDidChangeState(s => { if (s.status === status) { clearTimeout(timer); sub.dispose(); resolve(); } });
  });

  suiteSetup(async () => {
    api = await vscode.extensions.getExtension<ApimLocalApi>("jgarverick.apim-local")!.activate();
    const repo = vscode.Uri.joinPath(vscode.workspace.workspaceFolders![0].uri, "../../..").fsPath;
    operations = path.join(repo, "config", "apis");
  });

  suiteTeardown(async () => {
    await api?.controller.stop();
    await vscode.commands.executeCommand("workbench.action.closeAllEditors");
  });

  test("a stopped gateway offers to start", async () => {
    if (api.controller.current.status !== "stopped") await api.controller.stop();
    assert.deepStrictEqual(await titles(path.join(operations, "shop", "operations", "get-order", "policy.xml")), ["$(play) Start APIM Local"]);
  });

  test("a running gateway shows the operation's actions", async () => {
    await api.controller.start();
    await waitFor("running");
    assert.deepStrictEqual(await titles(path.join(operations, "shop", "operations", "get-order", "policy.xml")),
      ["Effective policy", "Generated code", "Send request", "Debug"]);
  });

  test("a policy with no expressions has no Generated code lens", async () => {
    assert.deepStrictEqual(await titles(path.join(operations, "shop", "operations", "list-products", "policy.xml")),
      ["Effective policy", "Send request", "Debug"]);
  });

  test("Effective policy opens the revision's effective policy", async () => {
    const uri = vscode.Uri.file(path.join(operations, "shop;rev=2", "operations", "get-order", "policy.xml"));
    await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(uri));
    const lenses = await vscode.commands.executeCommand<vscode.CodeLens[]>("vscode.executeCodeLensProvider", uri, 10);
    const effective = lenses.find(l => l.command?.title === "Effective policy")!;
    assert.strictEqual(effective.command!.arguments![0].api.revision, "2");
    await vscode.commands.executeCommand(effective.command!.command, ...effective.command!.arguments!);
    const editor = vscode.window.activeTextEditor!;
    assert.notStrictEqual(editor.document.uri.scheme, "file", "The effective policy opens as a virtual document.");
    assert.match(editor.document.getText(), /<policies>/);
  });

  test("the setting turns the lenses off", async () => {
    const config = vscode.workspace.getConfiguration("apimLocal");
    await config.update("codeLens.enabled", false, vscode.ConfigurationTarget.Workspace);
    try {
      assert.deepStrictEqual(await titles(path.join(operations, "shop", "operations", "get-order", "policy.xml")), []);
    } finally {
      await config.update("codeLens.enabled", undefined, vscode.ConfigurationTarget.Workspace);
    }
  });
});
