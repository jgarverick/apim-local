import * as path from "path";
import * as vscode from "vscode";
import { GatewayController } from "../controller";
import { hasPolicyExpression, operationForPolicyFile } from "../core/operations";

/**
 * Where the lenses apply: XML files, narrowed to operation policy files in provideCodeLenses. A glob
 * in the selector would miss artifacts folders outside the workspace.
 */
export const POLICY_LENS_SELECTOR: vscode.DocumentSelector = { language: "xml", scheme: "file" };

/** Whether a path is an operation's policy file in the APIOps layout. */
export function isOperationPolicyPath(file: string): boolean {
  return /[\\/]operations[\\/][^\\/]+[\\/]policy\.xml$/i.test(file);
}

/**
 * CodeLens above an operation's policy: Effective policy · Generated code · Send request · Debug.
 * The file maps to its operation through the gateway's configuration, so while the gateway is
 * stopped the only lens starts it. Generated code appears only when the file has expressions.
 */
export class PolicyLensProvider implements vscode.CodeLensProvider, vscode.Disposable {
  private readonly changed = new vscode.EventEmitter<void>();
  readonly onDidChangeCodeLenses = this.changed.event;
  private readonly subscriptions: vscode.Disposable[];

  constructor(private readonly controller: GatewayController) {
    this.subscriptions = [
      this.changed,
      controller.onDidChangeState(() => this.changed.fire()),
      controller.onDidChangeConfig(() => this.changed.fire()),
      vscode.workspace.onDidChangeConfiguration(e => { if (e.affectsConfiguration("apimLocal.codeLens")) this.changed.fire(); }),
    ];
  }

  provideCodeLenses(doc: vscode.TextDocument): vscode.CodeLens[] {
    if (!isOperationPolicyPath(doc.uri.fsPath)) return [];
    if (!vscode.workspace.getConfiguration("apimLocal").get<boolean>("codeLens.enabled", true)) return [];
    const root = this.controller.artifactsRoot;
    const line = Math.max(0, doc.getText().split(/\r?\n/).findIndex(l => /<policies\b/.test(l)));
    const range = new vscode.Range(line, 0, line, 0);
    const lens = (title: string, command: string, args: unknown[] = [], tooltip?: string) =>
      new vscode.CodeLens(range, { title, command, arguments: args, tooltip });

    const running = this.controller.current.status === "running" && this.controller.config;
    if (!running) {
      // Only offer to start when the file is under this workspace's artifacts, or the gateway's
      // location isn't known yet, so unrelated policy.xml files stay quiet.
      if (root && path.relative(root, doc.uri.fsPath).startsWith("..")) return [];
      return this.controller.current.status === "stopped"
        ? [lens("$(play) Start APIM Local", "apimLocal.start", [], "Start the gateway to see this operation's effective policy, generated code, and requests")]
        : [];
    }
    if (!root) return [];
    const relative = path.relative(root, doc.uri.fsPath);
    if (relative.startsWith("..") || path.isAbsolute(relative)) return [];
    const match = operationForPolicyFile(relative, this.controller.config?.apis ?? []);
    if (!match) return [];
    const node = { kind: "operation" as const, api: match.api, op: match.op };
    return [
      lens("Effective policy", "apimLocal.openEffectivePolicy", [node], "Open the policy the gateway runs for this operation, with the API, product, and global policies merged in"),
      ...hasPolicyExpression(doc.getText())
        ? [lens("Generated code", "apimLocal.openGeneratedCode", [node], "Open the C# the gateway compiled from this policy's expressions")]
        : [],
      lens("Send request", "apimLocal.sendRequest", [node], `Send ${match.op.method} ${match.op.urlTemplate} through the gateway`),
      lens("Debug", "apimLocal.debug", [], "Attach the .NET debugger to the gateway, so breakpoints in this policy stop"),
    ];
  }

  dispose(): void {
    for (const s of this.subscriptions) s.dispose();
  }
}
