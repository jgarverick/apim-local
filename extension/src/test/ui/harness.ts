import { downloadAndUnzipVSCode } from "@vscode/test-electron";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import { ElectronApplication, Frame, Locator, Page, _electron as electron } from "playwright-core";
import { escapeCssAttributeValue } from "./selector";

/**
 * Drives a real VS Code window for the UI tests: the extension under development, a copy of the sample
 * artifacts in a temporary workspace, and the gateway DLL in APIM_LOCAL_GATEWAY. Selectors target VS
 * Code's own markup, so the VS Code version is pinned; set APIM_LOCAL_UI_VSCODE to try another.
 */
export const VSCODE_VERSION = process.env.APIM_LOCAL_UI_VSCODE ?? "1.150.0";

const EXTENSION = path.resolve(__dirname, "../../..");
const REPO = path.resolve(EXTENSION, "..");

export class VsCode {
  private constructor(readonly app: ElectronApplication, readonly page: Page, readonly workspace: string, private readonly temp: string) {}

  static async launch(): Promise<VsCode> {
    const gateway = process.env.APIM_LOCAL_GATEWAY;
    if (!gateway) throw new Error("Set APIM_LOCAL_GATEWAY to the built ApimLocal.Gateway.dll.");
    const executable = await downloadAndUnzipVSCode(VSCODE_VERSION);

    const temp = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-ui-")));
    const workspace = path.join(temp, "contoso-apis");
    fs.cpSync(path.join(REPO, "config"), path.join(workspace, "artifacts"), { recursive: true });
    fs.copyFileSync(path.join(REPO, "apim-local.yaml"), path.join(workspace, "apim-local.yaml"));
    fs.mkdirSync(path.join(workspace, ".vscode"));
    fs.writeFileSync(path.join(workspace, ".vscode", "settings.json"), JSON.stringify({
      "apimLocal.local.gateway": gateway,
      // The sample's backend is the gateway's own echo endpoint on port 8080.
      "apimLocal.port": 8080,
    }, null, 2));
    fs.mkdirSync(path.join(temp, "user", "User"), { recursive: true });
    fs.writeFileSync(path.join(temp, "user", "User", "settings.json"), JSON.stringify({
      "workbench.startupEditor": "none",
      "workbench.tips.enabled": false,
      "workbench.secondarySideBar.defaultVisibility": "hidden",
      "chat.disableAIFeatures": true,
      "telemetry.telemetryLevel": "off",
      "update.mode": "none",
      "security.workspace.trust.enabled": false,
      "git.enabled": false,
      "window.restoreWindows": "none",
      "editor.minimap.enabled": false,
    }));

    const app = await electron.launch({
      executablePath: executable,
      args: [
        `--extensionDevelopmentPath=${EXTENSION}`,
        `--user-data-dir=${path.join(temp, "user")}`,
        `--extensions-dir=${path.join(temp, "extensions")}`,
        "--disable-extensions", "--disable-workspace-trust", "--skip-welcome", "--skip-release-notes",
        workspace,
      ],
    });
    const page = await app.firstWindow();
    const win = await app.browserWindow(page);
    await win.evaluate(w => w.setSize(1440, 960));
    await page.waitForSelector(".monaco-workbench", { timeout: 60000 });
    await page.waitForTimeout(2000);
    return new VsCode(app, page, workspace, temp);
  }

  async close(): Promise<void> {
    await this.app.close().catch(() => undefined);
    fs.rmSync(this.temp, { recursive: true, force: true });
  }

  /** Runs a command from the Command Palette by its title. */
  async command(title: string): Promise<void> {
    // Focus can move while the palette opens, for example when the gateway reloads, and that closes
    // it again, so try a few times.
    for (let attempt = 1; ; attempt++) {
      try {
        await this.page.keyboard.press("F1");
        const input = this.page.locator(".quick-input-widget input");
        await input.waitFor({ timeout: 5000 });
        await input.fill(`>${title}`, { timeout: 5000 });
        await this.page.locator(".quick-input-list .monaco-list-row", { hasText: title }).first().waitFor({ timeout: 10000 });
        await this.page.keyboard.press("Enter");
        return;
      } catch (err) {
        if (attempt === 3) throw err;
        await this.page.keyboard.press("Escape");
        await this.page.waitForTimeout(500);
      }
    }
  }

  /** The visible rows of the open quick pick. */
  quickPickRows(): Locator {
    return this.page.locator(".quick-input-widget .quick-input-list .monaco-list-row");
  }

  /** Picks the quick pick row with this text. */
  async pick(text: string): Promise<void> {
    await this.page.locator(".quick-input-widget .monaco-list-row", { hasText: text }).first().click();
  }

  /** Types into the open input box and presses Enter. */
  async answer(text: string): Promise<void> {
    const input = this.page.locator(".quick-input-widget input");
    await input.waitFor();
    await input.fill(text);
    await this.page.keyboard.press("Enter");
  }

  statusItem(): Locator {
    return this.page.locator("[id='jgarverick.apim-local.apimLocal.status']");
  }

  async waitForStatus(text: string, timeout = 90000): Promise<void> {
    await this.page.waitForFunction(
      t => (document.getElementById("jgarverick.apim-local.apimLocal.status")?.getAttribute("aria-label") ?? "").includes(t),
      text, { timeout });
  }

  async showApimLocal(): Promise<void> {
    // The command always shows the container; clicking its activity bar icon would hide an open one.
    await this.command("View: Show APIM Local");
    // With one visible view, VS Code hides its pane header and shows "APIM Local: Gateway" as the title.
    await this.page.locator(".part.sidebar .title-label", { hasText: "APIM Local" }).waitFor();
  }

  /** A view's pane, by its name, such as "APIs". */
  pane(name: string): Locator {
    return this.page.locator(`.pane:has(> .pane-header[aria-label^='${name} '])`);
  }

  async expandPane(name: string): Promise<void> {
    const header = this.page.locator(`.pane-header[aria-label^='${name} ']`);
    if (!(await header.getAttribute("class"))?.includes("expanded")) await header.click();
  }

  /** A tree row in a view, by the start of its accessible name (its label, then its description). */
  row(pane: string, name: string): Locator {
    return this.pane(pane).locator(`.monaco-list-row[aria-label^='${escapeCssAttributeValue(name)}']`).first();
  }

  /** Clicks a row's inline action, such as "Send Request". Inline actions show on hover. */
  async rowAction(row: Locator, action: string): Promise<void> {
    await row.hover();
    await row.locator(`.actions .action-label[aria-label^='${action}']`).click();
  }

  async titleAction(pane: string, action: string): Promise<void> {
    const header = this.page.locator(`.pane-header[aria-label^='${pane} ']`);
    await header.hover();
    await header.locator(`.actions .action-label[aria-label^='${action}']`).click();
  }

  /** The editor tab with this label, such as "get-order (effective).xml". */
  tab(label: string): Locator {
    return this.page.locator(`.tabs-container .tab[aria-label^='${label}']`).first();
  }

  async activeTab(): Promise<string> {
    return (await this.page.locator(".tabs-container .tab.active").first().getAttribute("aria-label")) ?? "";
  }

  /** The text that `after` decorations show in the active editor, such as the effective policy's sources. */
  async decorationTexts(): Promise<string[]> {
    return this.page.$$eval(".editor-instance.active .view-lines [class*='ced-'], .monaco-editor.focused .view-lines [class*='ced-'], .view-lines [class*='ced-']", els =>
      els.map(e => getComputedStyle(e, "::after").content).filter(c => c && c !== "none").map(c => c.replace(/^"|"$/g, "")));
  }

  /** The webview frame whose page has an element matching this selector. */
  async webviewFrame(selector: string, timeout = 20000): Promise<Frame> {
    const deadline = Date.now() + timeout;
    for (;;) {
      for (const f of this.page.frames()) {
        if (await f.$(selector).catch(() => null)) return f;
      }
      if (Date.now() > deadline) throw new Error(`No webview with ${selector}.`);
      await this.page.waitForTimeout(200);
    }
  }

  /** The clipboard's text. With `expected`, waits up to 5 seconds for it, since the copy is asynchronous. */
  async clipboard(expected?: string): Promise<string> {
    const read = () => this.app.evaluate(({ clipboard }) => clipboard.readText());
    let text = await read();
    for (let i = 0; expected !== undefined && text !== expected && i < 25; i++) {
      await this.page.waitForTimeout(200);
      text = await read();
    }
    return text;
  }

  async screenshot(file: string): Promise<void> {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    await this.page.screenshot({ path: file }).catch(() => undefined);
  }
}
