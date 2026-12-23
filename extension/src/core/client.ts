import { ApiInfo, SubscriptionInfo } from "./operations";
import { RequestDetail } from "./requests";

/**
 * The gateway's management API (`/_local/...`), with the management key when one is set. Uses the
 * global fetch in the extension host's Node runtime.
 */
export const KEY_HEADER = "X-ApimLocal-Key";

export interface GatewayInfo {
  name: string;
  version: string;
  apiVersion: number;
  processId: number;
  runtime: string;
  os: string;
  architecture: string;
  inContainer: boolean;
  urls: string[];
  paths: { artifacts: string; localSettings: string | null; overrides: string | null; generated: string };
  debugExpressions: boolean;
  expressionSourceMapping?: string;
  startedAt: string;
}

export interface GatewayDiagnostic {
  severity: "error" | "warning";
  code: string;
  message: string;
  file?: string;
  path?: string;
  line?: number;
  column?: number;
  generatedFile?: string | null;
  generatedLine?: number | null;
  text?: string;
}

export interface GatewayConfig {
  loadedAt?: string | null;
  sources?: string[];
  errors: string[];
  warnings?: string[];
  diagnostics?: GatewayDiagnostic[];
  expressions?: number;
  expressionGeneration?: number | null;
  generatedPath?: string | null;
  apis?: ApiInfo[];
  products?: { id: string; name: string; state: string; apis: string[] }[];
  subscriptions?: SubscriptionInfo[];
  policyNames?: string[];
  disabledInSettings?: string[];
  canMintTokens?: boolean;
  tokenDefaults?: Record<string, string>;
}

export interface ExpressionInfo {
  location: string;
  file: string;
  path: string | null;
  line: number | null;
  codeLine?: number | null;
  section: string | null;
  policy: string;
  generatedFile: string;
  generatedLine: number;
  method: string;
  isBlock: boolean;
}

export class GatewayHttpError extends Error {
  constructor(readonly status: number, message: string, readonly body?: string) {
    super(message);
    this.name = "GatewayHttpError";
  }

  /** True when the gateway wants a management key, or a different one. */
  get needsKey(): boolean {
    return this.status === 401;
  }
}

export class GatewayClient {
  readonly baseUrl: string;

  constructor(baseUrl: string, readonly key?: string, private readonly timeoutMs = 10000) {
    this.baseUrl = baseUrl.replace(/\/+$/, "");
  }

  headers(): Record<string, string> {
    return this.key ? { [KEY_HEADER]: this.key } : {};
  }

  url(path: string): string {
    return this.baseUrl + (path.startsWith("/") ? path : "/" + path);
  }

  async request<T>(method: string, path: string, body?: unknown, timeoutMs = this.timeoutMs): Promise<T> {
    let res: Response;
    try {
      res = await fetch(this.url(path), {
        method,
        headers: { ...this.headers(), ...(body === undefined ? {} : { "Content-Type": "application/json" }) },
        body: body === undefined ? undefined : JSON.stringify(body),
        // The key goes only to the address it was given for, so a redirect is an error.
        redirect: "error",
        signal: AbortSignal.timeout(timeoutMs),
      });
    } catch (err) {
      const reason = err instanceof Error && err.name === "TimeoutError" ? "timed out" : describe(err);
      throw new Error(`Couldn't reach the gateway at ${this.baseUrl} (${reason}).`);
    }
    const text = await res.text();
    if (!res.ok) {
      const message = res.status === 401
        ? `The gateway at ${this.baseUrl} needs a management key, or the key is wrong.`
        : `${method} ${path} returned ${res.status} ${res.statusText}.`;
      throw new GatewayHttpError(res.status, message, text);
    }
    return (text ? JSON.parse(text) : undefined) as T;
  }

  /** Resolves for "ok" and "degraded" (with an error count); a gateway whose configuration hasn't loaded yet answers 503. */
  health(timeoutMs?: number): Promise<{ status: "ok" | "degraded"; errors?: number }> {
    return this.request("GET", "/_local/health", undefined, timeoutMs);
  }

  info(timeoutMs?: number): Promise<GatewayInfo> {
    return this.request("GET", "/_local/api/info", undefined, timeoutMs);
  }

  config(): Promise<GatewayConfig> {
    return this.request("GET", "/_local/api/config");
  }

  reload(): Promise<unknown> {
    return this.request("POST", "/_local/api/reload");
  }

  shutdown(): Promise<unknown> {
    return this.request("POST", "/_local/api/shutdown", undefined, 3000);
  }

  /** The effective policy XML for an operation, with `__source` attributes. */
  async policy(api: string, op: string, product?: string): Promise<string> {
    const q = new URLSearchParams({ api, op });
    if (product) q.set("product", product);
    return (await this.request<{ xml: string }>("GET", `/_local/api/policy?${q}`)).xml;
  }

  requestDetail(id: string): Promise<RequestDetail> {
    return this.request("GET", `/_local/api/requests/${encodeURIComponent(id)}`);
  }

  clearRequests(): Promise<unknown> {
    return this.request("DELETE", "/_local/api/requests");
  }

  async expressions(): Promise<ExpressionInfo[]> {
    return (await this.request<{ expressions: ExpressionInfo[] }>("GET", "/_local/api/expressions")).expressions;
  }

  async toggles(): Promise<string[]> {
    return (await this.request<{ disabled: string[] }>("GET", "/_local/api/toggles")).disabled;
  }

  async setToggles(disabled: string[]): Promise<string[]> {
    return (await this.request<{ disabled: string[] }>("PUT", "/_local/api/toggles", { disabled })).disabled;
  }

  /** Turns one policy off or on, without touching the others. */
  async setPolicyDisabled(policy: string, disabled: boolean): Promise<string[]> {
    try {
      return (await this.request<{ disabled: string[] }>("PUT", `/_local/api/toggles/${encodeURIComponent(policy)}`, { disabled })).disabled;
    } catch (err) {
      if (!(err instanceof GatewayHttpError) || err.status !== 404) throw err;
      // Gateways before 1.3 only replace the whole list.
      const others = (await this.toggles()).filter(name => name !== policy);
      return this.setToggles(disabled ? [...others, policy] : others);
    }
  }

  resetRateLimits(): Promise<unknown> {
    return this.request("POST", "/_local/api/ratelimits/reset");
  }

  /** Mints a dev token. `body` takes sub, aud, iss, ttl, and extra claims. */
  async mintToken(body: { sub?: string; aud?: string; iss?: string; ttl?: number; claims?: Record<string, unknown> }): Promise<string> {
    return (await this.request<{ access_token: string }>("POST", "/_local/token", body)).access_token;
  }

  /** A session for an embedded control surface. Returns the page path, such as `/_local/ui?session=...`. */
  async uiSession(): Promise<string> {
    const res = await this.request<{ session: string; path: string }>("POST", "/_local/api/ui-session");
    return res.path;
  }
}

/** Counts the errors in a configuration, preferring structured diagnostics when the gateway sends them. */
export function errorCount(config: GatewayConfig): number {
  if (Array.isArray(config.diagnostics)) return config.diagnostics.filter(d => d.severity === "error").length;
  return config.errors?.length ?? 0;
}

export function describe(err: unknown): string {
  if (err instanceof Error) {
    const cause = (err as Error & { cause?: { code?: string; message?: string } }).cause;
    return cause?.code ?? cause?.message ?? err.message;
  }
  return String(err);
}
