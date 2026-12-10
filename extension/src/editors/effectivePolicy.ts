import * as vscode from "vscode";
import { GatewayController } from "../controller";
import { EffectivePolicyDocument, parseEffectivePolicy, parsePolicyUriPath, policyUriPath } from "../core/effectivePolicy";
import { PolicyScope, resolveSourceRef, scopeOf } from "../core/sources";

export const POLICY_SCHEME = "apim-local-policy";

/** The URI of an operation's effective policy: `apim-local-policy:/shop/get-order.xml?product=starter`. */
export function effectivePolicyUri(api: string, operation: string, product?: string): vscode.Uri {
  return vscode.Uri.from({ scheme: POLICY_SCHEME, path: policyUriPath(api, operation), query: product ? `product=${encodeURIComponent(product)}` : "" });
}

const SCOPE_COLORS: Record<PolicyScope, string> = {
  global: "charts.purple",
  product: "charts.orange",
  api: "charts.blue",
  operation: "charts.green",
  fragment: "charts.yellow",
  other: "descriptionForeground",
};

/**
 * Read-only documents with the merged policy for an operation. Each line shows the file and line it
 * came from, color-coded by scope, and Go to Definition opens that file. Open documents refresh when
 * the gateway reloads its configuration.
 */
export class EffectivePolicyProvider implements vscode.TextDocumentContentProvider, vscode.DefinitionProvider, vscode.Disposable {
  private readonly changed = new vscode.EventEmitter<vscode.Uri>();
  readonly onDidChange = this.changed.event;
  private readonly documents = new Map<string, EffectivePolicyDocument>();
  private readonly decorations = new Map<PolicyScope, vscode.TextEditorDecorationType>();
  private readonly subscriptions: vscode.Disposable[] = [];

  constructor(private readonly controller: GatewayController) {
    for (const [scope, color] of Object.entries(SCOPE_COLORS) as [PolicyScope, string][]) {
      this.decorations.set(scope, vscode.window.createTextEditorDecorationType({
        after: { color: new vscode.ThemeColor(color), margin: "0 0 0 2em", fontStyle: "italic" },
        rangeBehavior: vscode.DecorationRangeBehavior.ClosedClosed,
      }));
    }
    this.subscriptions.push(
      controller.onDidChangeConfig(() => this.refreshAll()),
      vscode.window.onDidChangeVisibleTextEditors(editors => editors.forEach(e => this.decorate(e))),
      vscode.workspace.onDidChangeTextDocument(e => {
        if (e.document.uri.scheme !== POLICY_SCHEME) return;
        vscode.window.visibleTextEditors.filter(ed => ed.document === e.document).forEach(ed => this.decorate(ed));
      }),
    );
  }

  /** Refreshes every open effective policy document. */
  refreshAll(): void {
    for (const doc of vscode.workspace.textDocuments) if (doc.uri.scheme === POLICY_SCHEME) this.changed.fire(doc.uri);
  }

  async provideTextDocumentContent(uri: vscode.Uri): Promise<string> {
    const target = parsePolicyUriPath(uri.path);
    const product = new URLSearchParams(uri.query).get("product") ?? undefined;
    const client = this.controller.gateway;
    if (!target) return "<!-- Not an effective policy address. -->\n";
    if (!client) {
      this.documents.delete(uri.toString());
      return "<!-- The gateway isn't running. Start it, and this document refreshes. -->\n";
    }
    try {
      const doc = parseEffectivePolicy(await client.policy(target.api, target.operation, product));
      this.documents.set(uri.toString(), doc);
      setTimeout(() => vscode.window.visibleTextEditors.filter(e => e.document.uri.toString() === uri.toString()).forEach(e => this.decorate(e)), 0);
      return doc.text;
    } catch (err) {
      this.documents.delete(uri.toString());
      return `<!-- Couldn't load the effective policy for ${target.api}/${target.operation}${product ? ` with product ${product}` : ""}: ${err instanceof Error ? err.message : String(err)} -->\n`;
    }
  }

  /** The source reference for each line of an open effective policy, for tests and other features. */
  sourcesFor(uri: vscode.Uri): (string | undefined)[] | undefined {
    return this.documents.get(uri.toString())?.sources;
  }

  private decorate(editor: vscode.TextEditor): void {
    if (editor.document.uri.scheme !== POLICY_SCHEME) return;
    const doc = this.documents.get(editor.document.uri.toString());
    const byScope = new Map<PolicyScope, vscode.DecorationOptions[]>();
    doc?.sources.forEach((ref, line) => {
      if (!ref || line >= editor.document.lineCount) return;
      const scope = scopeOf(ref);
      const end = editor.document.lineAt(line).range.end;
      const list = byScope.get(scope) ?? [];
      list.push({ range: new vscode.Range(end, end), renderOptions: { after: { contentText: ref } }, hoverMessage: `From ${ref} (${scope} scope). Use Go to Definition to open it.` });
      byScope.set(scope, list);
    });
    for (const [scope, type] of this.decorations) editor.setDecorations(type, byScope.get(scope) ?? []);
  }

  provideDefinition(document: vscode.TextDocument, position: vscode.Position): vscode.Location | undefined {
    const ref = this.documents.get(document.uri.toString())?.sources[position.line];
    const root = this.controller.artifactsRoot;
    const loc = ref && root ? resolveSourceRef(ref, root) : undefined;
    return loc ? new vscode.Location(vscode.Uri.file(loc.file), new vscode.Position(loc.line - 1, 0)) : undefined;
  }

  dispose(): void {
    this.subscriptions.forEach(d => d.dispose());
    this.decorations.forEach(d => d.dispose());
    this.changed.dispose();
  }
}
