#!/usr/bin/env node
// Records animated GIFs and MP4s of the VS Code extension for the README, docs, and blog posts.
// The README and the Marketplace listing use the GIFs, since neither plays a video file from the repo.
//
//   node scripts/demos.mjs --workspace <folder> --vsix <file> [--out ../docs/images] [--only send,reload,debug]
//
// Needs the same setup as scripts/screenshots.mjs (VS Code in .vscode-test, the apim-local tool on
// PATH, a normal user, and a display), plus ffmpeg, and gifsicle to compress the GIFs. It installs the C# extension for the debugging demo.
// Frames come from screenshots taken in a loop while the demo runs. Slow waits, such as the C# extension
// starting, are cut, and a drawn pointer shows where clicks land.
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { _electron as electron } from "playwright-core";

const extension = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const root = path.resolve(extension, "..");
const arg = (name, fallback) => { const i = process.argv.indexOf(`--${name}`); return i > 0 ? process.argv[i + 1] : fallback; };
const workspace = path.resolve(arg("workspace", ""));
const out = path.resolve(arg("out", path.join(root, "docs/images")));
const vsix = path.resolve(arg("vsix", ""));
const only = arg("only", "send,reload,debug").split(",");
if (!fs.existsSync(path.join(workspace, "artifacts"))) throw new Error("Pass --workspace, a folder with an artifacts folder.");
if (!fs.existsSync(vsix)) throw new Error("Pass --vsix, the packaged extension.");

const testDir = path.join(extension, ".vscode-test");
const build = fs.readdirSync(testDir).filter(d => d.startsWith("vscode-"))
  .sort((x, y) => y.localeCompare(x, undefined, { numeric: true }))[0];
if (!build) throw new Error("Run the extension's integration tests once so VS Code is downloaded.");
const executable = process.platform === "darwin"
  ? path.join(testDir, build, "Visual Studio Code.app/Contents/MacOS/Electron")
  : path.join(testDir, build, process.platform === "win32" ? "Code.exe" : "code");
const cli = path.join(testDir, build, "bin", process.platform === "win32" ? "code.cmd" : "code");

const tmp = process.env.TMPDIR ?? "/tmp";
const userDir = path.join(tmp, "apim-local-demos");
const framesRoot = path.join(tmp, "apim-local-demo-frames");
fs.rmSync(userDir, { recursive: true, force: true });
fs.mkdirSync(path.join(userDir, "User"), { recursive: true });
fs.writeFileSync(path.join(userDir, "User", "settings.json"), JSON.stringify({
  "workbench.colorTheme": "Default Dark Modern",
  "workbench.startupEditor": "none",
  "workbench.tips.enabled": false,
  "workbench.secondarySideBar.defaultVisibility": "hidden",
  "chat.disableAIFeatures": true,
  "telemetry.telemetryLevel": "off",
  "update.mode": "none",
  "extensions.ignoreRecommendations": true,
  "security.workspace.trust.enabled": false,
  "editor.minimap.enabled": false,
  "editor.fontSize": 15,
  "git.enabled": false,
  "window.restoreWindows": "none",
}, null, 2));
fs.mkdirSync(out, { recursive: true });
const extensionsDir = path.join(userDir, "extensions");
execFileSync(cli, ["--install-extension", vsix, "--force", `--extensions-dir=${extensionsDir}`, `--user-data-dir=${userDir}`], { stdio: "inherit" });
if (only.includes("debug")) execFileSync(cli, ["--install-extension", "ms-dotnettools.csharp", `--extensions-dir=${extensionsDir}`, `--user-data-dir=${userDir}`], { stdio: "inherit" });

const sleep = ms => new Promise(r => setTimeout(r, ms));
const policyFile = path.join(workspace, "artifacts", "apis", "shop", "operations", "get-order", "policy.xml");
const original = fs.readFileSync(policyFile, "utf8");

const app = await electron.launch({
  executablePath: executable,
  args: [`--user-data-dir=${userDir}`, `--extensions-dir=${extensionsDir}`,
    "--skip-welcome", "--skip-release-notes", "--disable-workspace-trust", "--force-device-scale-factor=1", workspace],
  env: { ...process.env },
});
const page = await app.firstWindow();
const win = await app.browserWindow(page);
await win.evaluate(w => { w.setSize(1280, 800); w.center(); });
await page.waitForSelector(".monaco-workbench", { timeout: 60000 });
await sleep(4000);

// A drawn pointer that follows Playwright's mouse. VS Code's Trusted Types policy rules out innerHTML.
await page.evaluate(() => {
  const ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg");
  svg.setAttribute("width", "24"); svg.setAttribute("height", "24"); svg.setAttribute("viewBox", "0 0 24 24");
  const p = document.createElementNS(ns, "path");
  p.setAttribute("d", "M3 2 L3 19 L7.5 14.5 L10.5 21 L13.2 19.8 L10.2 13.4 L16.5 13.4 Z");
  p.setAttribute("fill", "white"); p.setAttribute("stroke", "black"); p.setAttribute("stroke-width", "1.4");
  svg.appendChild(p);
  const c = document.createElement("div");
  c.id = "demo-pointer";
  Object.assign(c.style, { position: "fixed", left: "0", top: "0", zIndex: "2147483647", pointerEvents: "none", transform: "translate(-100px,-100px)" });
  c.appendChild(svg);
  document.body.appendChild(c);
  document.addEventListener("mousemove", e => { c.style.transform = `translate(${e.clientX - 3}px,${e.clientY - 2}px)`; }, true);
});
let pointer = { x: 640, y: 400 };
// Moves the pointer in steps. It's placed directly, since webviews keep mouse events from the workbench.
const moveTo = async (x, y) => {
  const from = pointer;
  for (let i = 1; i <= 16; i++) {
    const px = from.x + (x - from.x) * i / 16, py = from.y + (y - from.y) * i / 16;
    await page.mouse.move(px, py);
    await page.evaluate(([a, b]) => { document.getElementById("demo-pointer").style.transform = `translate(${a - 3}px,${b - 2}px)`; }, [px, py]);
    await sleep(12);
  }
  pointer = { x, y };
  await sleep(150);
};
const clickOn = async locator => {
  const box = await locator.boundingBox();
  if (!box) throw new Error("Nothing to click.");
  await moveTo(box.x + Math.min(box.width / 2, 60), box.y + box.height / 2);
  await page.mouse.click(pointer.x, pointer.y);
};
const park = () => moveTo(1180, 760);

const status = () => page.locator(".statusbar-item", { hasText: "APIM Local" }).first();
const waitForStatus = text => page.waitForFunction(t => [...document.querySelectorAll(".statusbar-item")].some(e => e.textContent.includes(t)), text, { timeout: 120000 });
const typeSlowly = text => page.keyboard.type(text, { delay: 45 });
const runCommand = async (title, { slow = true } = {}) => {
  await page.keyboard.press("F1");
  await sleep(slow ? 300 : 100);
  if (slow) await typeSlowly(title); else await page.keyboard.type(title);
  await sleep(slow ? 600 : 300);
  await page.keyboard.press("Enter");
};
const pickRow = text => page.locator(".quick-input-widget .monaco-list-row", { hasText: text }).first();
const openPolicy = async () => {
  await page.keyboard.press("Control+P");
  await page.keyboard.type("get-order/policy.xml");
  await sleep(800);
  await page.keyboard.press("Enter");
  await sleep(1200);
};
// Sends GET /orders/{orderId} through the Send Request quick picks.
const sendRequest = async () => {
  await runCommand("APIM Local: Send Request");
  await pickRow("/orders/{orderId}").waitFor({ timeout: 15000 });
  await typeSlowly("GET /orders/{orderId}");
  await sleep(500);
  await page.keyboard.press("Enter");
  await sleep(500);
  await page.locator(".quick-input-widget input").fill("");
  await typeSlowly("42");
  await sleep(400);
  await page.keyboard.press("Enter");
  await pickRow("local-dev").waitFor();
  await sleep(500);
  await clickOn(pickRow("local-dev"));
  await pickRow("Mint a dev token").waitFor();
  await sleep(500);
  await clickOn(pickRow("Mint a dev token"));
};

/**
 * Clicks the visible element with this text in the active webview. Element boxes inside a webview's
 * nested frames don't come back in window coordinates, so this adds the webview's own position.
 */
const clickInWebview = async text => {
  const outer = await page.evaluate(() => {
    const frames = [...document.querySelectorAll("iframe.webview")].map(f => f.getBoundingClientRect()).filter(r => r.width > 0 && r.height > 0);
    frames.sort((a, b) => b.width * b.height - a.width * a.height);
    return frames[0] && { x: frames[0].x, y: frames[0].y };
  });
  if (!outer) return false;
  for (let i = 0; i < 20; i++) {
    for (const f of page.frames()) {
      if (f === page.mainFrame()) continue;
      const l = f.getByText(text, { exact: true }).first();
      if (!await l.count().catch(() => 0)) continue;
      const r = await l.evaluate(e => { const b = e.getBoundingClientRect(); return { x: b.x, y: b.y, w: b.width, h: b.height }; });
      if (r.w === 0) continue;
      await moveTo(outer.x + r.x + Math.min(r.w / 2, 60), outer.y + r.y + r.h / 2);
      await page.mouse.click(pointer.x, pointer.y);
      return true;
    }
    await sleep(250);
  }
  return false;
};

/** Records `fn` as out/vscode-demo-<name>.gif. `fn` gets pause() and resume() to cut slow waits. */
const record = async (name, fn) => {
  const dir = path.join(framesRoot, name);
  fs.rmSync(dir, { recursive: true, force: true });
  fs.mkdirSync(dir, { recursive: true });
  const frames = [];
  let running = true, paused = false;
  const loop = (async () => {
    while (running) {
      const t = Date.now();
      if (!paused) {
        const buf = await page.screenshot({ type: "jpeg", quality: 92 }).catch(() => undefined);
        if (buf && !paused) frames.push({ buf, t });
      }
      const spent = Date.now() - t;
      if (spent < 90) await sleep(90 - spent);
    }
  })();
  try {
    await fn({ pause: () => { paused = true; }, resume: async () => { await sleep(200); paused = false; } });
    await sleep(600);
  } finally {
    running = false;
    await loop;
  }
  // Each frame lasts until the next one, capped so cut waits don't linger. The last frame holds.
  const list = [];
  frames.forEach((f, i) => {
    const file = path.join(dir, `f${String(i).padStart(5, "0")}.jpg`);
    fs.writeFileSync(file, f.buf);
    const next = frames[i + 1];
    const seconds = next ? Math.min((next.t - f.t) / 1000, 0.5) : 3;
    list.push(`file '${file}'`, `duration ${seconds.toFixed(3)}`);
  });
  list.push(`file '${path.join(dir, `f${String(frames.length - 1).padStart(5, "0")}.jpg`)}'`);
  fs.writeFileSync(path.join(dir, "list.txt"), list.join("\n") + "\n");
  const gif = path.join(out, `vscode-demo-${name}.gif`);
  execFileSync("ffmpeg", ["-y", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", path.join(dir, "list.txt"),
    "-vf", "fps=10,split[a][b];[a]palettegen=max_colors=160:stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle",
    gif]);
  // Lossy compression keeps text legible and cuts the GIF by more than half, when gifsicle is installed.
  try {
    execFileSync("gifsicle", ["-O3", "--lossy=80", "--colors", "128", "-b", gif]);
  } catch {
    console.log("  gifsicle isn't installed, so the GIF isn't compressed.");
  }
  // An MP4 for blogs and other pages that play video. It's smaller than the compressed GIF, and sharper.
  const mp4 = path.join(out, `vscode-demo-${name}.mp4`);
  execFileSync("ffmpeg", ["-y", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", path.join(dir, "list.txt"),
    "-vf", "fps=30,format=yuv420p", "-c:v", "libx264", "-preset", "veryfast", "-crf", "26", "-tune", "stillimage",
    "-movflags", "+faststart", "-an", mp4]);
  const mb = f => (fs.statSync(f).size / 1e6).toFixed(1);
  console.log(`  ${path.relative(root, gif)} (${mb(gif)} MB) and .mp4 (${mb(mp4)} MB): ${frames.length} frames`);
};

try {
  // The extension starts its own gateway, and the policy is open.
  await openPolicy();
  await status().click();
  await sleep(800);
  await page.keyboard.press("Enter");
  await waitForStatus("running");
  await runCommand("View: Show APIM Local", { slow: false });
  await sleep(1500);
  await park();

  if (only.includes("send")) {await record("send-request", async () => {
    await sleep(800);
    await sendRequest();
    await page.locator(".tabs-container .tab", { hasText: "GET /shop/orders/42" }).first().waitFor({ timeout: 15000 });
    await sleep(2500);
    // A step's source opens the policy at that line.
    if (await clickInWebview("apis/shop/operations/get-order/policy.xml:9")) await sleep(2500);
    await park();
  });}
  await page.locator(".tabs-container .tab", { hasText: "policy.xml" }).first().click();
  await runCommand("View: Close Other Editors in Group", { slow: false });
  await park();
  await sleep(1000);

  if (only.includes("reload")) {await record("hot-reload", async () => {
    await sleep(800);
    // Break the expression: MatchedParameters becomes MatchedParameter.
    await page.keyboard.press("Control+G");
    await page.keyboard.type("9");
    await page.keyboard.press("Enter");
    await page.keyboard.press("Control+F");
    await page.keyboard.type("MatchedParameters");
    await page.keyboard.press("Enter");
    await page.keyboard.press("Escape");
    await sleep(600);
    await page.keyboard.press("ArrowRight");
    await sleep(500);
    await page.keyboard.press("Backspace");
    await sleep(800);
    await page.keyboard.press("Control+S");
    await page.locator(".squiggly-error").first().waitFor({ timeout: 20000 });
    await sleep(1200);
    await page.keyboard.press("Control+Shift+M");
    await sleep(2500);
    // Fix it and save; the gateway reloads and the error clears.
    await page.locator(".tabs-container .tab", { hasText: "policy.xml" }).first().click();
    await sleep(300);
    await typeSlowly("s");
    await sleep(500);
    await page.keyboard.press("Control+S");
    await page.locator(".squiggly-error").first().waitFor({ state: "detached", timeout: 20000 });
    await park();
    await sleep(1200);
  });}
  fs.writeFileSync(policyFile, original);
  await runCommand("View: Hide Panel", { slow: false });
  await sleep(1500);

  if (only.includes("debug")) {await record("debugging", async ({ pause, resume }) => {
    await sleep(800);
    // A breakpoint on the policy's expression.
    const line = original.split(/\r?\n/).findIndex(l => l.includes('set-variable name="orderId"')) + 1;
    await page.keyboard.press("Control+G");
    await page.keyboard.type(String(line));
    await page.keyboard.press("Enter");
    await sleep(500);
    await page.keyboard.press("F9");
    await sleep(1200);
    await runCommand("APIM Local: Debug Gateway");
    // The C# extension's first start is slow; cut it.
    await sleep(1500);
    pause();
    await page.waitForSelector(".debug-toolbar", { timeout: 120000 });
    await sleep(2500);
    await resume();
    await sleep(1000);
    await sendRequest();
    await page.waitForSelector(".debug-top-stack-frame-line", { timeout: 30000 });
    await sleep(1500);
    await runCommand("View: Show Run and Debug", { slow: false });
    await sleep(1200);
    const locals = page.locator(".debug-variables .monaco-list-row", { hasText: "Locals" }).first();
    if (await locals.getAttribute("aria-expanded") === "false") await clickOn(locals);
    await sleep(1500);
    const contextRow = page.locator(".debug-variables .monaco-list-row", { hasText: /^\s*context\b/ }).first();
    if (await contextRow.count()) { await clickOn(contextRow); await sleep(1500); }
    await runCommand("Debug Console: Focus on Debug Console View", { slow: false });
    await sleep(500);
    await page.locator(".action-label[aria-label^='Clear Console']").first().click({ timeout: 3000 }).catch(() => undefined);
    await page.locator(".repl-input-wrapper").click();
    await typeSlowly('context.Request.MatchedParameters["orderId"]');
    await sleep(400);
    await page.keyboard.press("Enter");
    await sleep(2500);
    // Continue; the request completes and its detail opens.
    await clickOn(page.locator(".debug-toolbar .codicon-debug-continue").first());
    await page.locator(".tabs-container .tab", { hasText: "GET /shop/orders/42" }).first().waitFor({ timeout: 15000 });
    await park();
    await sleep(1500);
  });}
} finally {
  fs.writeFileSync(policyFile, original);
  await app.close().catch(() => undefined);
}
