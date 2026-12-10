import * as fs from "fs";
import * as vscode from "vscode";
import { GatewayController } from "../controller";
import { mapDockerSettingsPath, mapPrefix, resolveArtifactPath, resolveSourceRef } from "../core/sources";

/** Opens a file at a 1-based line, in a preview editor unless asked otherwise. */
export async function openFileAt(file: string, line?: number, options: { preview?: boolean; column?: vscode.ViewColumn } = {}): Promise<void> {
  if (!fs.existsSync(file)) {
    void vscode.window.showWarningMessage(`${file} doesn't exist on this machine.`);
    return;
  }
  const doc = await vscode.workspace.openTextDocument(vscode.Uri.file(file));
  const pos = new vscode.Position(Math.max(0, (line ?? 1) - 1), 0);
  await vscode.window.showTextDocument(doc, { selection: new vscode.Range(pos, pos), preview: options.preview ?? true, viewColumn: options.column });
}

/** Opens a gateway source reference, such as `apis/shop/policy.xml:7`, in the workspace. */
export async function openSourceRef(controller: GatewayController, ref: string): Promise<void> {
  const root = controller.artifactsRoot;
  if (!root) {
    void vscode.window.showWarningMessage("Couldn't find the gateway's artifacts folder on this machine.");
    return;
  }
  const loc = resolveSourceRef(ref, root);
  if (loc) await openFileAt(loc.file, loc.line);
}

/** Maps a path the gateway reported to this machine: artifacts paths and, in Docker, generated paths. */
export function localPath(controller: GatewayController, file: string): string {
  const info = controller.current.info;
  const generated = mapPrefix(file, info?.paths?.generated, controller.generatedRoot);
  if (generated !== file) return generated;
  const artifacts = mapPrefix(file, info?.paths?.artifacts, controller.artifactsRoot);
  if (artifacts !== file) return artifacts;
  const settings = controller.resolvedSettings;
  if (info?.paths) {
    const mapped = mapDockerSettingsPath(file, info?.inContainer === true && settings?.mode === "docker", info.paths, {
      localSettings: settings?.localSettingsPath,
      overrides: settings?.overridesPath,
    });
    if (mapped !== file) return mapped;
  }
  return controller.artifactsRoot ? resolveArtifactPath(file, controller.artifactsRoot) : file;
}
