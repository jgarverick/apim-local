/** A request in the gateway's log, as `/_local/api/requests` and `request` events return it. */
export interface RequestSummary {
  id: string;
  timestamp: string;
  method: string;
  path: string;
  query: string | null;
  apiId: string | null;
  operationId: string | null;
  productId: string | null;
  subscription: string | null;
  status: number;
  elapsedMs: number;
  outcome: string | null;
  errorReason?: string | null;
  policyCount?: number;
}

/** One stage snapshot: the client request, a backend request or response, or the client response. */
export interface StageSnapshot {
  method: string | null;
  url: string | null;
  status: number | null;
  headers: [string, string][];
  body: string | null;
  bodySize: number;
  bodyTruncated: boolean;
  bodyBinary: boolean;
}

export interface TraceStep {
  index: number;
  depth: number;
  section: string;
  policy: string;
  source: string | null;
  startMs: number;
  durationMs: number;
  status: string;
  note: string | null;
}

/** Why a request failed: the policy that raised it, as the gateway's on-error context sees it. */
export interface RequestError {
  source: string | null;
  reason: string | null;
  message: string | null;
  section: string | null;
}

export interface RequestDetail extends RequestSummary {
  error: RequestError | string | null;
  steps: TraceStep[];
  clientRequest: StageSnapshot | null;
  backend: { request: StageSnapshot | null; response: StageSnapshot | null }[];
  clientResponse: StageSnapshot | null;
}

/**
 * Filters requests by a text filter: words match the method, path, API, operation, subscription, or
 * status, and `2xx`-style words match a status class. All words must match.
 */
export function matchesFilter(r: RequestSummary, filter: string): boolean {
  const words = filter.trim().toLowerCase().split(/\s+/).filter(Boolean);
  return words.every(w => {
    const cls = /^([1-5])xx$/.exec(w);
    if (cls) return Math.floor(r.status / 100) === Number(cls[1]);
    const hay = [r.method, r.path + (r.query ?? ""), r.apiId, r.operationId, r.subscription, String(r.status)].join(" ").toLowerCase();
    return hay.includes(w);
  });
}

/** Headers that curl and the HTTP client set themselves, or that don't make sense to replay. */
const SKIP_HEADERS = new Set(["host", "content-length", "connection", "transfer-encoding", "accept-encoding"]);

export function replayHeaders(stage: StageSnapshot): [string, string][] {
  return stage.headers.filter(([k]) => !SKIP_HEADERS.has(k.toLowerCase()));
}

/** The client request's URL, pointed at the given gateway instead of the host it was sent to. */
export function replayUrl(stage: StageSnapshot, baseUrl: string): string {
  const url = new URL(stage.url ?? "/", "http://placeholder");
  return baseUrl.replace(/\/+$/, "") + url.pathname + url.search;
}

const shellQuote = (s: string) => `'${s.replace(/'/g, `'\\''`)}'`;

/** The request as a curl command. Bodies that the gateway truncated or saw as binary are left out. */
export function toCurl(stage: StageSnapshot, baseUrl: string): string {
  const method = stage.method ?? "GET";
  const lines = [`curl${method === "GET" ? "" : ` -X ${method}`} ${shellQuote(replayUrl(stage, baseUrl))}`];
  for (const [k, v] of replayHeaders(stage)) lines.push(`-H ${shellQuote(`${k}: ${v}`)}`);
  if (stage.body != null && !stage.bodyBinary && !stage.bodyTruncated) lines.push(`--data-raw ${shellQuote(stage.body)}`);
  return lines.join(" \\\n  ");
}

/** The request in the `.http` format of the REST Client extension and Visual Studio. */
export function toHttpFile(stage: StageSnapshot, baseUrl: string): string {
  const lines = [`${stage.method ?? "GET"} ${replayUrl(stage, baseUrl)}`];
  for (const [k, v] of replayHeaders(stage)) lines.push(`${k}: ${v}`);
  if (stage.body != null && !stage.bodyBinary && !stage.bodyTruncated) lines.push("", stage.body);
  return lines.join("\n") + "\n";
}
