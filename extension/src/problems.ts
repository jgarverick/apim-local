import * as fs from "fs";
import * as vscode from "vscode";
import { GatewayController } from "./controller";
import { GatewayConfig, GatewayDiagnostic } from "./core/client";
import { resolveArtifactPath } from "./core/sources";
import { localPath } from "./views/open";

/**
 * The gateway's load errors and warnings in the Problems panel, at the policy file and line. Compile
 * errors link to the generated code. The gateway reloads when a file changes, so fixing a problem and
 * saving clears it.
 */
export class Problems implements vscode.Disposable {
  readonly collection = vscode.languages.createDiagnosticCollection("apim-local");
  private readonly subscription: vscode.Disposable;

  constructor(private readonly controller: GatewayController) {
    this.subscription = controller.onDidChangeConfig(config => this.update(config));
  }

  update(config: GatewayConfig | undefined): void {
    this.collection.clear();
    if (!config?.diagnostics?.length) return;
    const byFile = new Map<string, vscode.Diagnostic[]>();
    const unplaced: string[] = [];
    for (const d of config.diagnostics) {
      const file = this.fileFor(d);
      if (!file) { unplaced.push(d.message); continue; }
      const list = byFile.get(file) ?? [];
      list.push(this.toDiagnostic(d));
      byFile.set(file, list);
    }
    for (const [file, list] of byFile) this.collection.set(vscode.Uri.file(file), list);
    // Errors without a file, such as a missing artifacts folder, go to the output channel instead.
    for (const message of unplaced) this.controller.log(`Configuration: ${message}`);
  }

  /** The diagnostic's file on this machine: the gateway's absolute path if it exists here, else its relative path under the artifacts folder. */
  private fileFor(d: GatewayDiagnostic): string | undefined {
    if (d.path) {
      const mapped = localPath(this.controller, d.path);
      if (fs.existsSync(mapped)) return mapped;
    }
    if (d.file && this.controller.artifactsRoot) return resolveArtifactPath(d.file, this.controller.artifactsRoot);
    return undefined;
  }

  private toDiagnostic(d: GatewayDiagnostic): vscode.Diagnostic {
    const line = Math.max(0, (d.line ?? 1) - 1);
    const col = Math.max(0, (d.column ?? 1) - 1);
    const range = new vscode.Range(line, d.column ? col : 0, line, Number.MAX_SAFE_INTEGER);
    const diag = new vscode.Diagnostic(range, d.message, d.severity === "warning" ? vscode.DiagnosticSeverity.Warning : vscode.DiagnosticSeverity.Error);
    diag.source = "apim-local";
    diag.code = d.code;
    if (d.generatedFile) {
      const generated = localPath(this.controller, d.generatedFile);
      const gl = Math.max(0, (d.generatedLine ?? 1) - 1);
      diag.relatedInformation = [new vscode.DiagnosticRelatedInformation(
        new vscode.Location(vscode.Uri.file(generated), new vscode.Range(gl, 0, gl, Number.MAX_SAFE_INTEGER)),
        "The expression in the generated code")];
    }
    return diag;
  }

  dispose(): void {
    this.subscription.dispose();
    this.collection.dispose();
  }
}
