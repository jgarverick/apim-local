import * as crypto from "crypto";
import * as vscode from "vscode";
import { GatewayController } from "../controller";
import { REQUEST_DETAIL_CSS, renderRequestDetail } from "../core/requestHtml";
import { RequestDetail, replayHeaders, replayUrl, toCurl, toHttpFile } from "../core/requests";
import { openFileAt, openSourceRef, localPath } from "../views/open";

/**
 * A request's detail in a webview: the policy trace and stage snapshots. Source labels and file locations
 * open in the editor, and the toolbar replays the request or copies it as curl or as a .http request.
 */
export class RequestDetailPanel {
  private static readonly panels = new Map<string, RequestDetailPanel>();

  static async show(controller: GatewayController, id: string): Promise<void> {
    const existing = RequestDetailPanel.panels.get(id);
    if (existing) {
      existing.panel.reveal();
      return;
    }
    const client = controller.gateway;
    if (!client) {
      void vscode.window.showInformationMessage("The gateway isn't running.");
      return;
    }
    let detail: RequestDetail;
    try {
      detail = await client.requestDetail(id);
    } catch (err) {
      void vscode.window.showErrorMessage(`Couldn't load the request: ${err instanceof Error ? err.message : String(err)}. The gateway keeps the last 500.`);
      return;
    }
    const title = `${detail.status} ${detail.method} ${detail.path}`;
    const panel = vscode.window.createWebviewPanel("apimLocal.request", title, { viewColumn: vscode.ViewColumn.Active, preserveFocus: false }, { enableScripts: true, enableFindWidget: true });
    RequestDetailPanel.panels.set(id, new RequestDetailPanel(panel, controller, detail));
  }

  /** The open detail panels, by request ID, for tests. */
  static openIds(): string[] {
    return [...RequestDetailPanel.panels.keys()];
  }

  private constructor(private readonly panel: vscode.WebviewPanel, private readonly controller: GatewayController, private readonly detail: RequestDetail) {
    const nonce = crypto.randomBytes(16).toString("base64");
    panel.webview.html = `<!DOCTYPE html>
<html lang="en"><head><meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'nonce-${nonce}'; script-src 'nonce-${nonce}';">
<style nonce="${nonce}">${REQUEST_DETAIL_CSS}</style></head>
<body>${renderRequestDetail(detail)}
<script nonce="${nonce}">
  const vscode = acquireVsCodeApi();
  document.addEventListener("click", e => {
    const a = e.target.closest("a[data-ref], a[data-file]");
    if (a) { e.preventDefault(); vscode.postMessage(a.dataset.ref ? { type: "ref", ref: a.dataset.ref } : { type: "file", file: a.dataset.file, line: Number(a.dataset.line) }); return; }
    const b = e.target.closest("button[data-action]");
    if (b) vscode.postMessage({ type: b.dataset.action });
  });
</script></body></html>`;
    panel.onDidDispose(() => RequestDetailPanel.panels.delete(detail.id));
    panel.webview.onDidReceiveMessage((m: { type: string; ref?: string; file?: string; line?: number }) => void this.onMessage(m));
  }

  private async onMessage(m: { type: string; ref?: string; file?: string; line?: number }): Promise<void> {
    switch (m.type) {
      case "ref":
        if (m.ref) await openSourceRef(this.controller, m.ref);
        break;
      case "file":
        if (m.file) await openFileAt(localPath(this.controller, m.file), m.line, { column: vscode.ViewColumn.One });
        break;
      case "replay":
        await vscode.commands.executeCommand("apimLocal.replayRequest", this.detail);
        break;
      case "curl":
      case "http": {
        const base = this.controller.current.baseUrl;
        if (!this.detail.clientRequest || !base) return;
        await vscode.env.clipboard.writeText(m.type === "curl" ? toCurl(this.detail.clientRequest, base) : toHttpFile(this.detail.clientRequest, base));
        vscode.window.setStatusBarMessage(`$(copy) Copied the request as ${m.type === "curl" ? "curl" : "a .http request"}`, 3000);
        break;
      }
    }
  }
}

/**
 * Sends a request through the gateway from the extension, then opens its detail. Returns the gateway's
 * request ID (from the x-apim-local-request-id header) and the response status.
 */
export async function sendAndShow(controller: GatewayController, method: string, url: string, headers: Record<string, string>, body?: string, show = true): Promise<{ id?: string; status: number }> {
  let res: Response;
  try {
    res = await fetch(url, { method, headers, body: body && !["GET", "HEAD"].includes(method) ? body : undefined, redirect: "manual", signal: AbortSignal.timeout(60000) });
    await res.arrayBuffer();
  } catch (err) {
    void vscode.window.showErrorMessage(`Couldn't send the request: ${err instanceof Error ? err.message : String(err)}`);
    return { status: 0 };
  }
  const id = res.headers.get("x-apim-local-request-id") ?? undefined;
  if (show && id) await RequestDetailPanel.show(controller, id);
  else if (show) vscode.window.setStatusBarMessage(`APIM Local: ${res.status} ${res.statusText}`, 5000);
  return { id, status: res.status };
}

/** Replays a request's client stage against the running gateway. */
export async function replay(controller: GatewayController, detail: RequestDetail): Promise<{ id?: string; status: number } | undefined> {
  const base = controller.current.baseUrl;
  const stage = detail.clientRequest;
  if (!base || !stage) return undefined;
  const body = stage.body != null && !stage.bodyBinary && !stage.bodyTruncated ? stage.body : undefined;
  return sendAndShow(controller, stage.method ?? "GET", replayUrl(stage, base), Object.fromEntries(replayHeaders(stage)), body);
}
