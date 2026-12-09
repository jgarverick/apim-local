import * as vscode from "vscode";
import { GatewayController } from "./controller";
import { ControlSurfacePanel } from "./ui/controlSurface";
import { StatusBar, showActions } from "./ui/statusBar";

/** What the extension returns from activate, for integration tests and other extensions. */
export interface ApimLocalApi {
  controller: GatewayController;
}

let controller: GatewayController | undefined;

export function activate(context: vscode.ExtensionContext): ApimLocalApi {
  const output = vscode.window.createOutputChannel("APIM Local");
  controller = new GatewayController(context, output);
  const c = controller;

  context.subscriptions.push(
    output,
    new StatusBar(c),
    vscode.commands.registerCommand("apimLocal.start", () => c.start()),
    vscode.commands.registerCommand("apimLocal.stop", () => c.stop()),
    vscode.commands.registerCommand("apimLocal.restart", () => c.restart()),
    vscode.commands.registerCommand("apimLocal.attach", (url?: string) => c.attach(typeof url === "string" ? url : undefined)),
    vscode.commands.registerCommand("apimLocal.reload", () => c.reload()),
    vscode.commands.registerCommand("apimLocal.openControlSurface", async () => {
      if (c.current.status !== "running") {
        const choice = await vscode.window.showInformationMessage("The gateway isn't running. Start it?", "Start");
        if (choice !== "Start") return;
        await c.start();
        if (!c.gateway) return;
      }
      await ControlSurfacePanel.show(c, context.extensionUri);
    }),
    vscode.commands.registerCommand("apimLocal.showOutput", () => output.show(true)),
    vscode.commands.registerCommand("apimLocal.showActions", () => showActions(c)),
    vscode.commands.registerCommand("apimLocal.clearManagementKey", () => c.forgetAttachKey()),
    vscode.workspace.onDidChangeConfiguration(e => {
      if (e.affectsConfiguration("apimLocal") && c.current.status === "running" && c.current.mode !== "attach") {
        void vscode.window.showInformationMessage("APIM Local settings changed. Restart the gateway to use them.", "Restart").then(choice => {
          if (choice === "Restart") void c.restart();
        });
      }
    }),
  );

  if (c.readSettings()?.autoStart && vscode.workspace.isTrusted) void c.start();
  return { controller: c };
}

export async function deactivate(): Promise<void> {
  // Stop a gateway the extension started, so no process or container outlives the window.
  await controller?.dispose();
  controller = undefined;
}
