import * as fs from "fs";
import * as os from "os";
import * as path from "path";

export type Mode = "local" | "docker" | "attach";

/** The extension's settings, as read from the `apimLocal` section for one workspace folder. */
export interface RawSettings {
  mode: Mode;
  artifactsPath: string;
  localSettingsPath: string;
  overridesPath: string;
  port: number;
  autoStart: boolean;
  generatedPath: string;
  debugExpressions: boolean;
  /** Where the debugger shows expression code: the policy XML, or the generated .g.cs files. */
  expressionSourceMapping: "policy" | "generated";
  env: Record<string, string>;
  local: { gateway: string; dotnetPath: string };
  docker: { image: string; composeFile: string; service: string };
  attach: { url: string };
}

/** Settings with variables replaced and paths resolved, ready to start a gateway. */
export interface ResolvedSettings extends RawSettings {
  workspaceFolder: string;
  artifactsPath: string;
  localSettingsPath: string;
  overridesPath: string;
  generatedPath: string;
}

/** Replaces `${workspaceFolder}`, `${userHome}`, and `${env:NAME}`. */
export function substitute(value: string, workspaceFolder: string, env: NodeJS.ProcessEnv = process.env): string {
  return value
    .replace(/\$\{workspaceFolder\}/g, workspaceFolder)
    .replace(/\$\{userHome\}/g, os.homedir())
    .replace(/\$\{env:([^}]+)\}/g, (_, name: string) => env[name] ?? "");
}

/** Resolves a setting to an absolute path, relative to the workspace folder. Empty stays empty. */
export function resolvePath(value: string, workspaceFolder: string): string {
  const v = substitute(value.trim(), workspaceFolder);
  if (!v) return "";
  const home = v === "~" || v.startsWith("~/") || v.startsWith("~\\") ? os.homedir() + v.slice(1) : v;
  return path.resolve(workspaceFolder, home);
}

const SKIP = new Set(["node_modules", ".git", ".apim-local", "bin", "obj", "dist", "out", ".vscode-test"]);

/**
 * Finds the APIOps artifacts folder: the shallowest folder under the root with an `apis` folder and a
 * `policy.xml` file, searched breadth-first up to `maxDepth` levels down.
 */
export function findArtifactsFolder(root: string, maxDepth = 4): string | undefined {
  let level = [root];
  for (let depth = 0; depth <= maxDepth && level.length; depth++) {
    const next: string[] = [];
    for (const dir of level) {
      if (isArtifactsFolder(dir)) return dir;
      let entries: fs.Dirent[];
      try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch { continue; }
      for (const e of entries.sort((a, b) => a.name.localeCompare(b.name))) {
        if (e.isDirectory() && !SKIP.has(e.name)) next.push(path.join(dir, e.name));
      }
    }
    level = next;
  }
  return undefined;
}

export function isArtifactsFolder(dir: string): boolean {
  return isDirectory(path.join(dir, "apis")) && isFile(path.join(dir, "policy.xml"));
}

/** `apim-local.yaml` in the artifacts folder, then in its parent, like the gateway itself. */
export function findLocalSettings(artifactsFolder: string): string | undefined {
  return [artifactsFolder, path.dirname(artifactsFolder)]
    .map(dir => path.join(dir, "apim-local.yaml"))
    .find(isFile);
}

export class SettingsError extends Error {}

/** Resolves paths and finds the artifacts and local settings when they aren't set. */
export function resolveSettings(raw: RawSettings, workspaceFolder: string): ResolvedSettings {
  const artifacts = resolvePath(raw.artifactsPath, workspaceFolder) || findArtifactsFolder(workspaceFolder);
  if (!artifacts && raw.mode !== "attach") {
    throw new SettingsError(
      "Couldn't find an APIOps artifacts folder (a folder with an apis folder and a policy.xml file) in the workspace. Set apimLocal.artifactsPath.");
  }
  if (artifacts && raw.mode !== "attach" && !isDirectory(artifacts)) {
    throw new SettingsError(`The artifacts folder ${artifacts} doesn't exist. Check apimLocal.artifactsPath.`);
  }
  const localSettings = resolvePath(raw.localSettingsPath, workspaceFolder) || (artifacts ? findLocalSettings(artifacts) ?? "" : "");
  return {
    ...raw,
    workspaceFolder,
    artifactsPath: artifacts ?? "",
    localSettingsPath: localSettings,
    overridesPath: resolvePath(raw.overridesPath, workspaceFolder),
    generatedPath: resolvePath(raw.generatedPath || "${workspaceFolder}/.apim-local/generated", workspaceFolder),
    env: Object.fromEntries(Object.entries(raw.env ?? {}).map(([k, v]) => [k, substitute(String(v), workspaceFolder)])),
    local: {
      gateway: substitute(raw.local.gateway.trim(), workspaceFolder) || "tool",
      dotnetPath: substitute(raw.local.dotnetPath.trim(), workspaceFolder) || "dotnet",
    },
    docker: { ...raw.docker, composeFile: substitute(raw.docker.composeFile.trim(), workspaceFolder) },
  };
}

export function isFile(p: string): boolean {
  try { return fs.statSync(p).isFile(); } catch { return false; }
}

export function isDirectory(p: string): boolean {
  try { return fs.statSync(p).isDirectory(); } catch { return false; }
}
