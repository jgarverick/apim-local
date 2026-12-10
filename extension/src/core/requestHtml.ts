import { RequestDetail, StageSnapshot, TraceStep } from "./requests";
import { findLocations, scopeOf } from "./sources";

/**
 * Renders a request's detail for the request detail webview: a summary, the policy trace, and the four
 * stages (client request, backend request, backend response, client response). Headers that policies
 * added, changed, or removed are marked, as in the control surface. Source labels and locations in error
 * text become links that the webview's script sends back to the extension.
 */
export function renderRequestDetail(r: RequestDetail): string {
  const backend = r.backend ?? [];
  const firstBackend = backend[0];
  const lastBackend = backend[backend.length - 1];
  const stages: string[] = [
    stage("Client request", r.clientRequest, undefined),
    ...backend.flatMap((b, i) => [
      stage(backend.length > 1 ? `Backend request ${i + 1}` : "Backend request", b.request, i === 0 ? r.clientRequest : backend[i - 1].request),
      stage(backend.length > 1 ? `Backend response ${i + 1}` : "Backend response", b.response, undefined),
    ]),
    stage("Client response", r.clientResponse, lastBackend?.response ?? undefined),
  ];
  if (!firstBackend) stages.splice(1, 0, `<section class="stage"><h3>Backend</h3><p class="muted">The gateway didn't call a backend for this request.</p></section>`);

  return `
<header>
  <h1><span class="status s${Math.floor(r.status / 100)}">${r.status}</span> ${esc(r.method)} <code>${esc(r.path + (r.query ?? ""))}</code></h1>
  <p class="muted">${[
    r.apiId ? `API <b>${esc(r.apiId)}</b>` : "No matching API",
    r.operationId ? `operation <b>${esc(r.operationId)}</b>` : "",
    r.productId ? `product <b>${esc(r.productId)}</b>` : "",
    r.subscription ? `subscription <b>${esc(r.subscription)}</b>` : "",
    `${r.elapsedMs.toFixed(1)} ms`,
    esc(new Date(r.timestamp).toLocaleString()),
  ].filter(Boolean).join(" · ")}</p>
  <div class="actions">
    <button data-action="replay">Replay</button>
    <button data-action="curl">Copy as curl</button>
    <button data-action="http">Copy as .http</button>
  </div>
</header>
${errorSection(r.error)}
<section>
  <h2>Policy trace</h2>
  ${trace(r.steps ?? [])}
</section>
<section>
  <h2>Stages</h2>
  ${stages.join("\n")}
</section>`;
}

function errorSection(error: RequestDetail["error"]): string {
  if (!error) return "";
  if (typeof error === "string") return `<section class="error"><h2>Error</h2><pre>${linkify(error)}</pre></section>`;
  const where = [error.section ? `in ${esc(error.section)}` : "", error.source ? `at ${sourceLink(error.source)}` : ""].filter(Boolean).join(" ");
  return `<section class="error"><h2>Error${error.reason ? `: ${esc(error.reason)}` : ""}</h2>
  ${where ? `<p>${where}</p>` : ""}${error.message ? `<pre>${linkify(error.message)}</pre>` : ""}</section>`;
}

function sourceLink(ref: string): string {
  return `<a href="#" class="src scope-${scopeOf(ref)}" data-ref="${esc(ref)}">${esc(ref)}</a>`;
}

function trace(steps: TraceStep[]): string {
  if (!steps.length) return `<p class="muted">No policies ran.</p>`;
  const rows = steps.map(s => `
    <tr class="${s.status === "ok" ? "" : "bad"}">
      <td class="num">${s.index + 1}</td>
      <td>${esc(s.section)}</td>
      <td style="padding-left:${8 + s.depth * 16}px"><b>${esc(s.policy)}</b>${s.note ? `<div class="note">${linkify(s.note)}</div>` : ""}</td>
      <td>${s.source ? sourceLink(s.source) : ""}</td>
      <td class="num">${s.startMs.toFixed(1)}</td>
      <td class="num">${s.durationMs.toFixed(2)}</td>
      <td>${esc(s.status)}</td>
    </tr>`).join("");
  return `<table class="trace"><thead><tr><th>#</th><th>Section</th><th>Policy</th><th>Source</th><th>Start ms</th><th>ms</th><th>Status</th></tr></thead><tbody>${rows}</tbody></table>`;
}

/** Compares headers with the stage before, so the view can mark what policies changed. */
export function headerChanges(current: [string, string][], previous: [string, string][] | undefined): { name: string; value: string; change: "added" | "changed" | "removed" | "" }[] {
  const prev = new Map((previous ?? []).map(([k, v]) => [k.toLowerCase(), v]));
  const cur = new Map(current.map(([k, v]) => [k.toLowerCase(), v]));
  type Change = "added" | "changed" | "removed" | "";
  const rows: { name: string; value: string; change: Change }[] = current.map(([name, value]) => ({
    name, value,
    change: !previous ? "" as const : !prev.has(name.toLowerCase()) ? "added" as const : prev.get(name.toLowerCase()) !== value ? "changed" as const : "" as const,
  }));
  if (previous) for (const [name, value] of previous) if (!cur.has(name.toLowerCase())) rows.push({ name, value, change: "removed" });
  return rows;
}

function stage(title: string, s: StageSnapshot | null, previous: StageSnapshot | null | undefined): string {
  if (!s) return `<section class="stage"><h3>${esc(title)}</h3><p class="muted">Not captured.</p></section>`;
  const line = s.status != null ? `${s.status}` : `${esc(s.method ?? "")} ${esc(s.url ?? "")}`;
  const headers = headerChanges(s.headers ?? [], previous?.headers).map(h =>
    `<tr class="${h.change}"><td>${esc(h.name)}</td><td>${esc(h.value)}</td><td class="chg">${h.change}</td></tr>`).join("");
  return `
<section class="stage">
  <h3>${esc(title)}</h3>
  <p><code>${line}</code></p>
  <table class="headers"><tbody>${headers || `<tr><td class="muted">No headers</td></tr>`}</tbody></table>
  ${body(s)}
</section>`;
}

function body(s: StageSnapshot): string {
  if (s.bodyBinary) return `<p class="muted">Binary body, ${s.bodySize} bytes.</p>`;
  if (s.body == null || s.body === "") return `<p class="muted">No body.</p>`;
  let text = s.body;
  try { text = JSON.stringify(JSON.parse(s.body), null, 2); } catch { /* Not JSON: show as is. */ }
  return `<pre class="body">${esc(text)}</pre>${s.bodyTruncated ? `<p class="muted">Truncated: ${s.bodySize} bytes in all.</p>` : ""}`;
}

/** Escapes text, then turns file locations in it into links. */
export function linkify(text: string): string {
  let out = "";
  let at = 0;
  for (const loc of findLocations(text)) {
    out += esc(text.slice(at, loc.start));
    out += `<a href="#" data-file="${esc(loc.file)}" data-line="${loc.line}">${esc(text.slice(loc.start, loc.end))}</a>`;
    at = loc.end;
  }
  return out + esc(text.slice(at));
}

export function esc(text: string): string {
  return text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
}

/** The webview's styles: VS Code theme variables, so it follows the editor's theme. */
export const REQUEST_DETAIL_CSS = `
body { font-family: var(--vscode-font-family); font-size: var(--vscode-font-size); color: var(--vscode-foreground); padding: 0 20px 40px; }
h1 { font-size: 1.4em; font-weight: 600; margin: 16px 0 4px; }
h2 { font-size: 1.1em; margin: 24px 0 8px; border-bottom: 1px solid var(--vscode-panel-border); padding-bottom: 4px; }
h3 { font-size: 1em; margin: 16px 0 4px; }
code, pre { font-family: var(--vscode-editor-font-family); font-size: var(--vscode-editor-font-size); }
pre { background: var(--vscode-textCodeBlock-background); padding: 8px 10px; overflow-x: auto; white-space: pre-wrap; word-break: break-word; }
.muted { color: var(--vscode-descriptionForeground); }
.status { padding: 1px 8px; border-radius: 10px; color: var(--vscode-badge-foreground); background: var(--vscode-badge-background); }
.status.s2 { background: var(--vscode-testing-iconPassed); color: var(--vscode-editor-background); }
.status.s4 { background: var(--vscode-editorWarning-foreground); color: var(--vscode-editor-background); }
.status.s5 { background: var(--vscode-errorForeground); color: var(--vscode-editor-background); }
.actions { margin: 10px 0; display: flex; gap: 8px; }
button { background: var(--vscode-button-secondaryBackground); color: var(--vscode-button-secondaryForeground); border: 0; padding: 4px 12px; cursor: pointer; }
button:hover { background: var(--vscode-button-secondaryHoverBackground); }
table { border-collapse: collapse; width: 100%; }
th, td { text-align: left; padding: 3px 8px; border-bottom: 1px solid var(--vscode-panel-border); vertical-align: top; }
th { color: var(--vscode-descriptionForeground); font-weight: normal; }
td.num { text-align: right; font-variant-numeric: tabular-nums; }
tr.bad td { color: var(--vscode-errorForeground); }
.note { color: var(--vscode-descriptionForeground); }
a { color: var(--vscode-textLink-foreground); text-decoration: none; }
a:hover { text-decoration: underline; }
.scope-global { color: var(--vscode-charts-purple); } .scope-product { color: var(--vscode-charts-orange); }
.scope-api { color: var(--vscode-charts-blue); } .scope-operation { color: var(--vscode-charts-green); }
.scope-fragment { color: var(--vscode-charts-yellow); }
.headers td:first-child { width: 30%; font-family: var(--vscode-editor-font-family); }
.headers td { font-family: var(--vscode-editor-font-family); word-break: break-all; }
.headers td.chg { width: 70px; color: var(--vscode-descriptionForeground); font-family: var(--vscode-font-family); }
tr.added td { background: var(--vscode-diffEditor-insertedLineBackground); }
tr.changed td { background: var(--vscode-editorWarning-background, rgba(200,160,0,.15)); }
tr.removed td { background: var(--vscode-diffEditor-removedLineBackground); text-decoration: line-through; }
.error pre { border-left: 3px solid var(--vscode-errorForeground); }
`;
