import * as fs from "fs";
import * as path from "path";
import { samePath } from "./sources";

/** Where the Aspire hosting package describes the gateways it started, next to each artifacts folder. */
export const ASPIRE_FILE_GLOB = "**/.apim-local/aspire.json";

/** The file's version this extension reads. The hosting package changes it only when it breaks readers. */
const FILE_VERSION = 1;

/** A gateway that an Aspire AppHost started. Paths are this machine's, whatever the gateway sees. */
export interface AspireGateway {
  name: string;
  url: string;
  managementKey?: string;
  mode: "container" | "tool" | "project";
  processId?: number;
  containerId?: string;
  artifactsPath?: string;
  settingsPath?: string;
  overridesPath?: string;
}

/** The gateways in an `aspire.json` file's text. Entries that aren't valid are left out. */
export function parseAspireFile(text: string): AspireGateway[] {
  let json: { version?: unknown; gateways?: unknown };
  try { json = JSON.parse(text); } catch { return []; }
  if (json?.version !== FILE_VERSION || !Array.isArray(json.gateways)) return [];
  return json.gateways.map(toGateway).filter(g => g !== undefined);
}

function toGateway(entry: Record<string, unknown> | null): AspireGateway | undefined {
  const text = (name: string) => typeof entry?.[name] === "string" && entry[name] ? entry[name] as string : undefined;
  const name = text("name");
  const url = text("url");
  const mode = text("mode");
  const origin = url && loopbackOrigin(url);
  if (!name || !origin || (mode !== "container" && mode !== "tool" && mode !== "project")) return undefined;
  // The ID goes on a docker command line, so it can only be an ID.
  const containerId = text("containerId");
  return {
    name, url: origin, mode,
    managementKey: text("managementKey"),
    processId: typeof entry?.processId === "number" ? entry.processId : undefined,
    containerId: containerId && /^[0-9a-f]{12,64}$/.test(containerId) ? containerId : undefined,
    artifactsPath: text("artifactsPath"), settingsPath: text("settingsPath"), overridesPath: text("overridesPath"),
  };
}

/**
 * The origin of a URL on this machine, or undefined for any other. Aspire publishes gateways on this machine only, and at
 * the root, so another host, a path, or a query isn't something it wrote.
 */
export function loopbackOrigin(url: string): string | undefined {
  if (!/^https?:\/\/[^/?#\\]+\/?$/i.test(url)) return undefined;
  let parsed: URL;
  try { parsed = new URL(url); } catch { return undefined; }
  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") return undefined;
  if (parsed.username || parsed.password || parsed.pathname !== "/" || parsed.search || parsed.hash) return undefined;
  const host = parsed.hostname.toLowerCase();
  const local = host === "localhost" || host.endsWith(".localhost") || host === "[::1]" || /^127(\.\d{1,3}){3}$/.test(host);
  return local ? parsed.origin : undefined;
}

/** Aspire publishes gateways on this machine only, so any other address isn't one it wrote. */
export function isLoopback(url: string): boolean {
  return loopbackOrigin(url) !== undefined;
}

export function readAspireFile(file: string): AspireGateway[] {
  try { return parseAspireFile(fs.readFileSync(file, "utf8")); } catch { return []; }
}

/**
 * The gateways that run a given artifacts folder. With no folder to compare, every gateway qualifies: the workspace has
 * no artifacts of its own that a gateway could be confused with.
 */
export function gatewaysOn(gateways: AspireGateway[], artifactsFolder: string | undefined): AspireGateway[] {
  if (!artifactsFolder) return gateways;
  const real = (folder: string) => { try { return fs.realpathSync.native(folder); } catch { return path.resolve(folder); } };
  const own = real(artifactsFolder);
  return gateways.filter(g => g.artifactsPath && samePath(real(g.artifactsPath), own));
}

/** True for the same run of a gateway. A restart gives it a new process or container. */
export function sameGateway(a: AspireGateway, b: AspireGateway): boolean {
  return a.name === b.name && a.url === b.url && a.processId === b.processId && a.containerId === b.containerId;
}
