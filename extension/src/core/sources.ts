import * as path from "path";

/** A policy source location: a file and a 1-based line. */
export interface SourceLocation {
  file: string;
  line: number;
  column?: number;
}

/**
 * Parses the gateway's source references, such as `apis/shop/policy.xml:7` or
 * `policy fragments/require-jwt/policy.xml:2`. Paths are relative to the artifacts folder unless absolute.
 */
export function parseSourceRef(ref: string | null | undefined): { file: string; line: number } | undefined {
  if (!ref) return undefined;
  const m = /^(.+?):(\d+)(?::\d+)?$/.exec(ref.trim());
  if (!m) return undefined;
  return { file: m[1], line: Number(m[2]) };
}

/** Resolves a gateway source reference to a file in the workspace. */
export function resolveSourceRef(ref: string | null | undefined, artifactsRoot: string): SourceLocation | undefined {
  const parsed = parseSourceRef(ref);
  if (!parsed) return undefined;
  return { file: resolveArtifactPath(parsed.file, artifactsRoot), line: parsed.line };
}

/** Resolves a path the gateway reported relative to its artifacts folder. Absolute paths stay as they are. */
export function resolveArtifactPath(file: string, artifactsRoot: string): string {
  if (path.isAbsolute(file) || /^[a-zA-Z]:[\\/]/.test(file)) return file;
  return path.join(artifactsRoot, ...file.split("/"));
}

/**
 * Maps a path the gateway sees to this machine. In Docker, the gateway writes generated sources under
 * its own folder (such as /apim-local/generated), which is mounted from the workspace.
 */
export function mapPrefix(file: string, from: string | undefined, to: string | undefined): string {
  if (!from || !to) return file;
  const norm = (p: string) => p.replace(/\\/g, "/").replace(/\/+$/, "");
  const f = norm(file);
  const prefix = norm(from);
  if (f !== prefix && !f.startsWith(prefix + "/")) return file;
  const rest = f.slice(prefix.length).split("/").filter(Boolean);
  return path.join(to, ...rest);
}

/** Maps settings files from an extension-owned Docker gateway to their resolved host paths. */
export function mapDockerSettingsPath(
  file: string,
  ownedDockerContainer: boolean,
  gateway: { localSettings?: string | null; overrides?: string | null },
  host: { localSettings?: string; overrides?: string },
): string {
  if (!ownedDockerContainer) return file;
  if (gateway.localSettings && host.localSettings && file === gateway.localSettings) return host.localSettings;
  if (gateway.overrides && host.overrides && file === gateway.overrides) return host.overrides;
  return file;
}

/** True when two paths name the same file: normalized, and ignoring case on Windows and macOS. */
export function samePath(a: string, b: string, platform = process.platform): boolean {
  const norm = (p: string) => path.normalize(p).replace(/[\\/]+$/, "");
  return platform === "linux" ? norm(a) === norm(b) : norm(a).toLowerCase() === norm(b).toLowerCase();
}

export type PolicyScope = "global" | "product" | "api" | "operation" | "fragment" | "other";

/** Which scope a policy source belongs to, for color-coding: global, product, API, operation, or fragment. */
export function scopeOf(ref: string | null | undefined): PolicyScope {
  const file = parseSourceRef(ref)?.file.replace(/\\/g, "/") ?? "";
  if (!file) return "other";
  if (file === "policy.xml") return "global";
  if (file.startsWith("policy fragments/")) return "fragment";
  if (file.startsWith("products/")) return "product";
  if (/^apis\/[^/]+\/operations\//.test(file)) return "operation";
  if (file.startsWith("apis/")) return "api";
  return "other";
}

/**
 * Finds source references in free text, such as an error message or stack trace: `policy.xml:12`,
 * `apis/x/policy.xml:3`, and `/path/file.g.cs:line 42`. Returns each match's position and location.
 */
export function findLocations(text: string): { start: number; end: number; file: string; line: number }[] {
  const out: { start: number; end: number; file: string; line: number }[] = [];
  // Path segments have no spaces, except the APIOps "policy fragments" folder.
  const seg = "(?:policy fragments|[\\w.;=-]+)";
  const re = new RegExp(`((?:[A-Za-z]:)?[\\\\/]?(?:${seg}[\\\\/])*(?:policy\\.xml|[\\w.;=-]+\\.g\\.cs|[\\w.;=-]+\\.ya?ml))(?::line |:)(\\d+)`, "g");
  for (let m = re.exec(text); m; m = re.exec(text)) {
    out.push({ start: m.index, end: m.index + m[0].length, file: m[1], line: Number(m[2]) });
  }
  return out;
}
