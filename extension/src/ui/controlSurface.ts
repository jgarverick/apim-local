import * as crypto from "crypto";
import * as vscode from "vscode";
import { GatewayController } from "../controller";

/**
 * The gateway's control surface (/_local/ui) in an editor panel. The panel's own page has no script: it
 * frames the control surface through `asExternalUri`, so it also works over Remote - SSH and Codespaces.
 * The frame opens with a UI session that the extension mints with the management key, so the key never
 * reaches any page.
 */
export class ControlSurfacePanel implements vscode.Disposable {
  private static current?: ControlSurfacePanel;
  private readonly disposables: vscode.Disposable[] = [];
  private shownUrl?: string;

  static async show(controller: GatewayController, extensionUri: vscode.Uri): Promise<void> {
    if (ControlSurfacePanel.current) {
      ControlSurfacePanel.current.panel.reveal();
      return;
    }
    const panel = vscode.window.createWebviewPanel("apimLocal.controlSurface", "APIM Local", vscode.ViewColumn.Active, {
      // The framed control surface needs scripts; this page's own policy still allows none.
      enableScripts: true,
      retainContextWhenHidden: true,
    });
    panel.iconPath = vscode.Uri.joinPath(extensionUri, "media", "icon.png");
    ControlSurfacePanel.current = new ControlSurfacePanel(panel, controller);
    await ControlSurfacePanel.current.update();
  }

  private constructor(private readonly panel: vscode.WebviewPanel, private readonly controller: GatewayController) {
    this.disposables.push(
      panel.onDidDispose(() => this.dispose()),
      // Refresh when the gateway starts on another port, restarts, or stops.
      controller.onDidChangeState(s => {
        if (s.status === "running" ? s.baseUrl !== this.shownUrl : this.shownUrl !== undefined && s.status !== "starting") void this.update();
      }),
    );
  }

  private async update(): Promise<void> {
    const client = this.controller.gateway;
    const nonce = crypto.randomBytes(16).toString("base64");
    if (!client) {
      this.shownUrl = undefined;
      this.panel.webview.html = page(nonce, undefined, `<p>The gateway isn't running. Start it from the APIM Local status bar item, and this panel connects to it.</p>`);
      return;
    }
    try {
      const path = await client.uiSession();
      const external = await vscode.env.asExternalUri(vscode.Uri.parse(client.baseUrl));
      const origin = external.toString(true).replace(/\/+$/, "");
      this.shownUrl = client.baseUrl;
      this.panel.webview.html = page(nonce, origin, `<iframe src="${attr(origin + path)}" title="APIM Local control surface" allow="clipboard-read; clipboard-write"></iframe>`);
    } catch (err) {
      this.shownUrl = undefined;
      this.panel.webview.html = page(nonce, undefined, `<p>Couldn't open the control surface: ${html(err instanceof Error ? err.message : String(err))}</p>`);
    }
  }

  dispose(): void {
    ControlSurfacePanel.current = undefined;
    this.disposables.forEach(d => d.dispose());
    this.panel.dispose();
  }
}

/** The panel's page: no script, styles by nonce, and frames only from the gateway's origin. */
function page(nonce: string, frameOrigin: string | undefined, body: string): string {
  const csp = [
    "default-src 'none'",
    `style-src 'nonce-${nonce}'`,
    frameOrigin ? `frame-src ${frameOrigin}` : "",
  ].filter(Boolean).join("; ");
  return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="${csp}">
<style nonce="${nonce}">
  html, body { margin: 0; padding: 0; height: 100%; overflow: hidden; }
  iframe { display: block; width: 100%; height: 100%; border: 0; }
  p { margin: 24px; font-family: var(--vscode-font-family); color: var(--vscode-descriptionForeground); }
</style>
</head>
<body>${body}</body>
</html>`;
}

function attr(value: string): string {
  return value.replace(/&/g, "&amp;").replace(/"/g, "&quot;");
}

function html(value: string): string {
  return value.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}
