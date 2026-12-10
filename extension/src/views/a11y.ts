import * as vscode from "vscode";

/**
 * Names a tree item by what it shows, its label and description, for screen readers. Without this,
 * VS Code announces the tooltip, which can leave out the label itself (such as GET /orders/{orderId}).
 */
export function nameByContent(item: vscode.TreeItem): vscode.TreeItem {
  const label = typeof item.label === "string" ? item.label : item.label?.label ?? "";
  const description = typeof item.description === "string" ? item.description : "";
  item.accessibilityInformation = { label: description ? `${label}, ${description}` : label };
  return item;
}
