import * as assert from "assert";
import * as fs from "fs";
import * as path from "path";
import { VsCode } from "./harness";

/**
 * UI tests: drive a real VS Code window the way a person does, clicking the status bar, views, rows,
 * checkboxes, and webviews, and reading what's on screen. They run in order against one gateway, and
 * stop at the first failure, with a screenshot in test-results/ui.
 */
describe("APIM Local in the VS Code UI", function () {
  this.timeout(120000);
  let vs: VsCode;
  const policyFile = () => path.join(vs.workspace, "artifacts", "apis", "shop", "operations", "get-order", "policy.xml");

  before(async function () {
    this.timeout(600000);
    vs = await VsCode.launch();
  });

  afterEach(async function () {
    if (this.currentTest?.state === "failed" && vs) {
      await vs.screenshot(path.resolve(__dirname, "../../../test-results/ui", `${this.currentTest.title.replace(/[^\w-]+/g, "-")}.png`));
    }
  });

  after(async () => {
    await vs?.command("APIM Local: Stop Gateway").catch(() => undefined);
    await vs?.page.waitForTimeout(1500);
    await vs?.close();
  });

  it("the status bar item shows the actions for a stopped gateway", async () => {
    await vs.statusItem().waitFor();
    assert.strictEqual(await vs.statusItem().getAttribute("aria-label"), "APIM Local");
    await vs.statusItem().click();
    await vs.quickPickRows().first().waitFor();
    const labels = await vs.quickPickRows().allTextContents();
    assert.ok(labels.some(l => l.includes("Start")), labels.join(" | "));
    assert.ok(labels.some(l => l.includes("Attach to a running gateway")));
    assert.ok(labels.some(l => l.includes("Show output")));
    await vs.page.keyboard.press("Escape");
  });

  it("the Gateway view's welcome content starts the gateway", async () => {
    await vs.showApimLocal();
    await vs.page.locator(".welcome-view-content a", { hasText: "Start Gateway" }).click();
    await vs.waitForStatus("APIM Local: running · Local · :8080");
    await vs.row("Gateway", "Running · Local, http://127.0.0.1:8080").waitFor();
  });

  it("the Gateway view lists subscriptions, and copies a key", async () => {
    const row = vs.row("Gateway", "local-dev, local-dev-key");
    await row.waitFor();
    const copied = vs.page.locator(".statusbar-item", { hasText: "Copied the key for local-dev" });
    await vs.rowAction(row, "Copy Key");
    await copied.waitFor();
    let text = await vs.clipboard("local-dev-key");
    if (text !== "local-dev-key") {
      // The Linux runner's X clipboard occasionally drops the first write.
      await copied.waitFor({ state: "detached" });
      await vs.rowAction(row, "Copy Key");
      await copied.waitFor();
      text = await vs.clipboard("local-dev-key");
    }
    assert.strictEqual(text, "local-dev-key");
  });

  it("the APIs view lists APIs, revisions, and operations", async () => {
    await vs.row("APIs", "Shop API, /shop").waitFor();
    await vs.row("APIs", "Shop API, /shop;rev=2 · rev 2").waitFor();
    await vs.row("APIs", "GET /orders/{orderId}, Get order").waitFor();
    await vs.row("APIs", "POST /orders, Create order").waitFor();
  });

  it("an operation opens its effective policy, with each line's source", async () => {
    await vs.row("APIs", "GET /orders/{orderId}, Get order").click();
    await vs.tab("get-order (effective).xml").waitFor();
    await vs.page.waitForFunction(() => [...document.querySelectorAll(".view-lines [class*='ced-']")].some(e => getComputedStyle(e, "::after").content.includes("policy.xml")), null, { timeout: 15000 });
    const sources = await vs.decorationTexts();
    assert.ok(sources.includes("policy.xml:4"), sources.slice(0, 5).join(", "));
    assert.ok(sources.some(s => s.startsWith("policy fragments/require-jwt/policy.xml:")));
    assert.ok(sources.some(s => s.startsWith("apis/shop/operations/get-order/policy.xml:")));
  });

  it("Go to Definition on an effective policy line opens the source policy", async () => {
    await vs.page.locator(".view-line", { hasText: 'set-variable name="orderId"' }).first().click();
    await vs.page.keyboard.press("F12");
    await vs.page.waitForFunction(() => (document.querySelector(".tabs-container .tab.active")?.getAttribute("aria-label") ?? "").startsWith("policy.xml"), null, { timeout: 10000 });
    const expected = fs.readFileSync(policyFile(), "utf8").split(/\r?\n/).findIndex(l => l.includes('set-variable name="orderId"')) + 1;
    await vs.page.waitForFunction(n => (document.getElementById("status.editor.selection")?.textContent ?? "").startsWith(`Ln ${n},`), expected, { timeout: 10000 });
  });

  it("Send Request on an operation asks for its inputs and opens the request's detail", async () => {
    await vs.rowAction(vs.row("APIs", "GET /orders/{orderId}, Get order"), "Send Request");
    await vs.answer("42");
    await vs.pick("local-dev");
    await vs.pick("Mint a dev token");
    await vs.tab("200 GET /shop/orders/42").waitFor({ timeout: 20000 });
    const frame = await vs.webviewFrame("table.trace");
    assert.ok((await frame.locator("table.trace tbody tr").count()) >= 10);
    const stages = await frame.locator("h3").allTextContents();
    assert.deepStrictEqual(stages, ["Client request", "Backend request", "Backend response", "Client response"]);
    assert.ok(await frame.locator("tr.added td", { hasText: "x-user-id" }).count(), "marks the header the policy added");
  });

  it("a source link in the request detail opens the policy file", async () => {
    const frame = await vs.webviewFrame("table.trace");
    await frame.locator("a[data-ref^='apis/shop/operations/get-order/policy.xml']").first().click();
    await vs.page.waitForFunction(() => (document.querySelector(".tabs-container .tab.active")?.getAttribute("aria-label") ?? "").startsWith("policy.xml"), null, { timeout: 10000 });
  });

  it("CodeLens above the operation policy shows its actions and opens the generated code", async () => {
    const lens = vs.page.locator(".monaco-editor .codelens-decoration").first();
    await lens.waitFor({ timeout: 15000 });
    assert.strictEqual((await lens.innerText()).replace(/\s+/g, " ").trim(), "Effective policy | Generated code | Send request | Debug");
    await lens.locator("a", { hasText: "Generated code" }).click();
    await vs.page.waitForFunction(() => /\.cs\b/.test(document.querySelector(".tabs-container .tab.active")?.getAttribute("aria-label") ?? ""), null, { timeout: 10000 });
  });

  it("the Requests view shows the request and filters by status", async () => {
    await vs.row("Requests", "200 GET /shop/orders/42").waitFor();
    await vs.titleAction("Requests", "Filter Requests");
    await vs.answer("4xx");
    await vs.pane("Requests").locator(".message", { hasText: "No requests match the filter." }).waitFor();
    await vs.row("Requests", "200 GET").waitFor({ state: "detached", timeout: 5000 });
    await vs.titleAction("Requests", "Clear Filter");
    await vs.row("Requests", "200 GET /shop/orders/42").waitFor();
  });

  it("replaying a request from the Requests view sends it again", async () => {
    const before = await vs.pane("Requests").locator(".monaco-list-row[aria-label^='200 GET /shop/orders/42']").count();
    await vs.rowAction(vs.row("Requests", "200 GET /shop/orders/42"), "Replay Request");
    await vs.page.waitForFunction(n => document.querySelectorAll(".monaco-list-row[aria-label^='200 GET /shop/orders/42']").length > n, before, { timeout: 10000 });
    await vs.command("View: Close All Editors");
  });

  it("a policy's checkbox turns it off at run time, and back on", async () => {
    await vs.expandPane("Policies");
    await vs.pane("Policies").locator(".monaco-list-row").first().click();
    await vs.page.keyboard.type("set-header");
    const box = vs.pane("Policies").locator(".custom-view-tree-node-item-checkbox[aria-label^='set-header']");
    await box.waitFor();
    assert.strictEqual(await box.getAttribute("aria-checked"), "true");
    await box.click();
    await vs.row("Policies", "set-header, off until restart").waitFor();
    assert.strictEqual(await vs.pane("Policies").locator(".custom-view-tree-node-item-checkbox[aria-label^='set-header']").getAttribute("aria-checked"), "false");
    await vs.pane("Policies").locator(".custom-view-tree-node-item-checkbox[aria-label^='set-header']").click();
    await vs.pane("Policies").locator(".monaco-list-row[aria-label='set-header']").waitFor();
  });

  it("a compile error shows in Problems and the status bar, and clears when fixed", async () => {
    const original = fs.readFileSync(policyFile(), "utf8");
    try {
      fs.writeFileSync(policyFile(), original.replace('context.Request.MatchedParameters["orderId"]', 'context.Request.MatchedParameter["orderId"]'));
      await vs.page.waitForFunction(() => /:8080\s+1$/.test(document.getElementById("jgarverick.apim-local.apimLocal.status")?.getAttribute("aria-label") ?? ""), null, { timeout: 20000 });
      await vs.command("Focus on Problems View");
      const problem = vs.page.locator(".markers-panel .monaco-list-row", { hasText: "MatchedParameter" });
      await problem.waitFor();
      assert.match((await problem.textContent()) ?? "", /Ln 9/);
    } finally {
      fs.writeFileSync(policyFile(), original);
    }
    await vs.waitForStatus("APIM Local: running · Local · :8080");
    await vs.page.locator(".markers-panel .monaco-list-row", { hasText: "MatchedParameter" }).waitFor({ state: "detached", timeout: 20000 });
  });

  it("Stop in the Gateway view stops the gateway and shows the welcome content", async () => {
    await vs.showApimLocal();
    await vs.titleAction("Gateway", "Stop Gateway");
    await vs.page.locator(".welcome-view-content a", { hasText: "Start Gateway" }).waitFor({ timeout: 20000 });
    // The view resets when the stop begins; the status bar settles once the process exits.
    await vs.page.waitForFunction(
      () => document.getElementById("jgarverick.apim-local.apimLocal.status")?.getAttribute("aria-label") === "APIM Local",
      null, { timeout: 30000 });
  });
});
