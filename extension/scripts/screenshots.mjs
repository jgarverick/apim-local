#!/usr/bin/env node
// Captures screenshots of the VS Code extension for the README, docs, and blog posts.
//
//   npm run screenshots -- --workspace <folder> [--theme dark|light] [--out ../docs/images] [--vsix <file>]
//
// With --vsix, it installs that package, so the window looks like a normal install rather than an
// Extension Development Host. Run it as a normal user: VS Code marks windows run as root.
// Runs VS Code (the build the integration tests download to .vscode-test) with this extension, against
// a workspace with an artifacts folder and apim-local.yaml. The apim-local .NET tool must be on PATH.
// Build first (npm run build). On Linux without a display, run it under xvfb-run. The flow: a gateway already running on port 8080 triggers the attach offer; then the
// extension starts its own gateway and shows its output, sends sample traffic through the control
// surface panel, and opens the status bar's actions, an effective policy, a request's detail, and a
// compile error in Problems.
import { execFileSync, spawn } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { _electron as electron } from "playwright-core";

const extension = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const root = path.resolve(extension, "..");
const arg = (name, fallback) => { const i = process.argv.indexOf(`--${name}`); return i > 0 ? process.argv[i + 1] : fallback; };
const workspace = path.resolve(arg("workspace", ""));
const theme = arg("theme", "dark");
const out = path.resolve(arg("out", path.join(root, "docs/images")));
const vsix = arg("vsix") && path.resolve(arg("vsix"));
// --debug also installs the C# extension and captures the debugger stopped in a policy file.
const debugShots = process.argv.includes("--debug");
if (!fs.existsSync(path.join(workspace, "artifacts"))) throw new Error("Pass --workspace, a folder with an artifacts folder.");

const testDir = path.join(extension, ".vscode-test");
// The newest build, when the tests have downloaded more than one.
const build = fs.readdirSync(testDir).filter(d => d.startsWith("vscode-"))
  .sort((x, y) => y.localeCompare(x, undefined, { numeric: true }))[0];
if (!build) throw new Error("Run the extension's integration tests once so VS Code is downloaded.");
const executable = process.platform === "darwin"
  ? path.join(testDir, build, "Visual Studio Code.app/Contents/MacOS/Electron")
  : path.join(testDir, build, process.platform === "win32" ? "Code.exe" : "code");

const userDir = path.join(process.env.TMPDIR ?? "/tmp", `apim-local-shots-${theme}`);
fs.rmSync(userDir, { recursive: true, force: true });
fs.mkdirSync(path.join(userDir, "User"), { recursive: true });
fs.writeFileSync(path.join(userDir, "User", "settings.json"), JSON.stringify({
  "workbench.colorTheme": theme === "dark" ? "Default Dark Modern" : "Default Light Modern",
  "workbench.startupEditor": "none",
  "workbench.tips.enabled": false,
  "workbench.secondarySideBar.defaultVisibility": "hidden",
  "chat.disableAIFeatures": true,
  "telemetry.telemetryLevel": "off",
  "update.mode": "none",
  "extensions.ignoreRecommendations": true,
  "security.workspace.trust.enabled": false,
  "editor.minimap.enabled": false,
  "git.enabled": false,
  "window.restoreWindows": "none",
}, null, 2));
fs.mkdirSync(out, { recursive: true });
const extensionsDir = path.join(userDir, "extensions");
if (vsix) {
  const cli = process.platform === "win32" ? path.join(testDir, build, "bin", "code.cmd") : path.join(testDir, build, "bin", "code");
  execFileSync(cli, ["--install-extension", vsix, "--force", `--extensions-dir=${extensionsDir}`, `--user-data-dir=${userDir}`], { stdio: "inherit" });
  if (debugShots) execFileSync(cli, ["--install-extension", "ms-dotnettools.csharp", `--extensions-dir=${extensionsDir}`, `--user-data-dir=${userDir}`], { stdio: "inherit" });
}

const sleep = ms => new Promise(r => setTimeout(r, ms));

// 1. A gateway already running on port 8080, as if started from a terminal.
const external = spawn("apim-local", ["--port", "8080", "--artifacts", path.join(workspace, "artifacts"), "--settings", path.join(workspace, "apim-local.yaml")],
  { stdio: "ignore", env: process.env, shell: process.platform === "win32" });
await sleep(6000);

const app = await electron.launch({
  executablePath: executable,
  args: [
    ...(vsix ? [] : [`--extensionDevelopmentPath=${extension}`]),
    `--user-data-dir=${userDir}`,
    `--extensions-dir=${extensionsDir}`,
    ...(process.env.APIM_LOCAL_SHOTS_TRACE ? ["--log=trace"] : []),
    "--skip-welcome", "--skip-release-notes", "--disable-workspace-trust", "--force-device-scale-factor=2",
    workspace,
  ],
  env: { ...process.env },
});
const page = await app.firstWindow();
const win = await app.browserWindow(page);
await win.evaluate(w => { w.setSize(1440, 900); w.center(); });
await page.waitForSelector(".monaco-workbench", { timeout: 60000 });
await sleep(4000);

const shot = async name => {
  await page.mouse.move(720, 300);
  await sleep(700);
  const file = path.join(out, `vscode-${name}-${theme}.png`);
  await page.screenshot({ path: file });
  console.log(`  ${path.relative(root, file)}`);
};
const status = () => page.locator(".statusbar-item", { hasText: "APIM Local" }).first();
const waitForStatus = text => page.waitForFunction(t => [...document.querySelectorAll(".statusbar-item")].some(e => e.textContent.includes(t)), text, { timeout: 120000 });
const runCommand = async title => {
  await page.keyboard.press("F1");
  await page.keyboard.type(title);
  await sleep(400);
  await page.keyboard.press("Enter");
};

// Open a policy, so the editor shows what the gateway runs.
const openPolicy = async () => {
  await page.keyboard.press("Control+P");
  await page.keyboard.type("get-order/policy.xml");
  await sleep(800);
  await page.keyboard.press("Enter");
  await sleep(1200);
};
await openPolicy();

// 2. Start finds the running gateway and offers to attach.
await status().click();
await sleep(800);
await page.keyboard.press("Enter"); // Start
await page.getByRole("button", { name: "Attach" }).waitFor({ timeout: 15000 });
await shot("attach-offer");
await page.getByRole("button", { name: "Attach" }).click();
await waitForStatus("Attached");
await shot("attached");
await runCommand("APIM Local: Stop Gateway");
await waitForStatus("APIM Local");
external.kill();
await sleep(1500);

// 3. The extension starts its own gateway with the .NET tool.
await status().click();
await sleep(800);
await page.keyboard.press("Enter");
await waitForStatus("running");
await sleep(1500);
await runCommand("APIM Local: Show Output");
await sleep(1000);
await shot("output");
await runCommand("View: Hide Panel");

// 4. The control surface, with sample traffic sent from inside it, so it carries its UI session.
// Hide the side bar so the panel has the room it has in a typical window.
await runCommand("View: Toggle Primary Side Bar Visibility");
await runCommand("APIM Local: Open Control Surface");
const frame = await (async () => {
  for (let i = 0; i < 100; i++) {
    const f = page.frames().find(fr => fr.url().includes("/_local/ui"));
    if (f) return f;
    await sleep(200);
  }
  throw new Error("The control surface frame didn't load.");
})();
await frame.waitForSelector("#cfgPill.ok", { timeout: 30000 });
await frame.evaluate(async () => {
  const token = (await (await lfetch("/_local/token", { method: "POST", body: JSON.stringify({ sub: "josh" }) })).json()).access_token;
  const auth = { "Ocp-Apim-Subscription-Key": "local-dev-key", Authorization: "Bearer " + token };
  const send = (p, o = {}) => fetch(p, { ...o, headers: { ...auth, ...(o.headers ?? {}) } }).catch(() => undefined);
  await send("/shop/orders/1", { headers: { "Ocp-Apim-Subscription-Key": "" } });
  await send("/shop/products");
  await send("/shop/orders", { method: "POST", headers: { "Content-Type": "text/plain" }, body: "x" });
  await send("/shop/orders", { method: "POST", headers: { "Content-Type": "application/json" }, body: '{"sku":"A"}' });
  await send("/shop;rev=2/orders/1");
  await send("/shop/orders/0");
  await send("/does-not-exist");
  await send("/shop/orders/42");
});
await frame.evaluate(() => { location.hash = "#/requests"; });
const row = frame.locator("#reqRows > *", { hasText: "/shop/orders/42" }).first();
await row.waitFor({ timeout: 10000 });
await row.click();
await shot("control-surface");

// 5. The status bar's actions, next to the policy. The control surface frame
// has keyboard focus, so click the policy's tab to bring focus back to the workbench.
await page.locator(".tabs-container .tab", { hasText: "policy.xml" }).first().click();
await sleep(800);
await runCommand("View: Toggle Primary Side Bar Visibility");
await status().click();
await sleep(800);
await shot("status-bar-actions");
await page.keyboard.press("Escape");

// 6. The APIM Local views, with an operation's effective policy and its source decorations.
await runCommand("View: Show APIM Local");
await sleep(1200);
await runCommand("APIM Local: Open Effective Policy");
await page.keyboard.type("GET /orders/{orderId}");
await sleep(600);
await page.keyboard.press("Enter");
await sleep(2500);
await shot("effective-policy");

// 7. A request's detail, opened from the Requests view.
await page.locator(".monaco-list-row", { hasText: "200 GET /shop/orders/42" }).first().click();
await sleep(2500);
await shot("request-detail");
await page.locator(".tabs-container .tab", { hasText: "policy.xml" }).first().click();
await sleep(500);

// 8. A compile error in Problems, at the policy line. The gateway reloads on save.
const policyFile = path.join(workspace, "artifacts", "apis", "shop", "operations", "get-order", "policy.xml");
const original = fs.readFileSync(policyFile, "utf8");
fs.writeFileSync(policyFile, original.replace('context.Request.MatchedParameters["orderId"]', "context.Request.MatchedParameter[\"orderId\"]"));
try {
  await sleep(4000);
  await page.keyboard.press("Control+Shift+M");
  await sleep(1500);
  await shot("problems");
} finally {
  fs.writeFileSync(policyFile, original);
}
await sleep(2500);

// 9. Debugging: a breakpoint on the policy's expression line, stopped with its values.
if (debugShots) try {
  await page.locator(".tabs-container .tab", { hasText: "policy.xml" }).first().click();
  const line = fs.readFileSync(policyFile, "utf8").split(/\r?\n/).findIndex(l => l.includes('set-variable name="orderId"')) + 1;
  await page.keyboard.press("Control+G");
  await page.keyboard.type(String(line));
  await page.keyboard.press("Enter");
  await page.keyboard.press("F9");
  await runCommand("APIM Local: Debug Gateway");
  // The C# extension's first start can take a while.
  await page.waitForSelector(".debug-toolbar", { timeout: 90000 });
  await sleep(2000);
  await runCommand("APIM Local: Send Request");
  // Wait for the operation picker, so the text doesn't land in the editor.
  await page.locator(".quick-input-widget .monaco-list-row", { hasText: "/orders/{orderId}" }).first().waitFor({ timeout: 15000 });
  await page.locator(".quick-input-widget input").fill("GET /orders/{orderId}");
  await sleep(500);
  await page.keyboard.press("Enter");
  await page.locator(".quick-input-widget input").fill("42");
  await page.keyboard.press("Enter");
  await page.locator(".quick-input-widget .monaco-list-row", { hasText: "local-dev" }).first().click();
  await page.locator(".quick-input-widget .monaco-list-row", { hasText: "Mint a dev token" }).first().click();
  await page.waitForSelector(".debug-top-stack-frame-line", { timeout: 30000 });
  await runCommand("View: Show Run and Debug");
  await sleep(1500);
  const locals = page.locator(".debug-variables .monaco-list-row", { hasText: "Locals" }).first();
  if (await locals.getAttribute("aria-expanded") === "false") await locals.click();
  // Evaluate the policy's expression in a clean Debug Console.
  await runCommand("Debug Console: Focus on Debug Console View");
  await sleep(500);
  await page.keyboard.press("Control+L");
  await sleep(300);
  await page.keyboard.type('context.Request.MatchedParameters["orderId"]');
  await page.keyboard.press("Enter");
  await sleep(1500);
  await shot("debugging");
  await page.keyboard.press("F5");
  await sleep(1500);
} catch (err) {
  await runCommand("Debug Console: Focus on Debug Console View").catch(() => undefined);
  await runCommand("Notifications: Show Notifications").catch(() => undefined);
  await sleep(1500);
  await page.screenshot({ path: path.join(out, `debug-failure-${theme}.png`) });
  throw err;
}

await runCommand("APIM Local: Stop Gateway");
await waitForStatus("APIM Local");
await app.close();
