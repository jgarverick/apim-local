/** APIs, operations, and subscriptions as `/_local/api/config` returns them. */
export interface ApiInfo {
  id: string;
  name: string;
  displayName: string;
  route: string;
  revision: string | null;
  isCurrent: boolean;
  version: string | null;
  versioningScheme: string | null;
  versionHeaderName: string | null;
  versionQueryName: string | null;
  subscriptionRequired: boolean;
  subscriptionKeyHeaderName: string | null;
  products: string[];
  operations: OperationInfo[];
}

export interface OperationInfo {
  id: string;
  name: string;
  method: string;
  urlTemplate: string;
}

export interface SubscriptionInfo {
  name: string;
  displayName: string;
  scope: string;
  state: string;
  key: string | null;
  secondaryKey: string | null;
}

/** The `{name}` parameters in a URL template, in order, without duplicates. */
export function templateParams(template: string): string[] {
  const names: string[] = [];
  for (const m of template.matchAll(/\{([^}*?=]+)[^}]*\}/g)) if (!names.includes(m[1])) names.push(m[1]);
  return names;
}

/**
 * The URL to call an operation: the API's route (with `;rev=N` for a revision that isn't current),
 * the template with parameters filled in, and the version as a query parameter for query-versioned APIs.
 * Returns the headers a header-versioned API needs, too.
 */
export function operationRequest(api: ApiInfo, op: OperationInfo, params: Record<string, string>, baseUrl: string): { url: string; headers: Record<string, string> } {
  const route = "/" + api.route.replace(/^\/+|\/+$/g, "");
  // The gateway reports a revision's route with its ;rev=N already, such as /shop;rev=2.
  const revision = !api.isCurrent && api.revision && !route.includes(";rev=") ? `;rev=${api.revision}` : "";
  const [templatePath, templateQuery] = op.urlTemplate.split("?");
  const filled = templatePath.replace(/\{([^}*?=]+)[^}]*\}/g, (_, name: string) => encodeURIComponent(params[name] ?? ""));
  const url = new URL(baseUrl.replace(/\/+$/, "") + (route === "/" ? "" : route) + revision + (filled.startsWith("/") ? filled : "/" + filled));
  if (templateQuery) {
    for (const pair of templateQuery.split("&")) {
      const [k, v = ""] = pair.split("=");
      const m = /^\{([^}]+)\}$/.exec(v);
      url.searchParams.set(k, m ? params[m[1]] ?? "" : v);
    }
  }
  const headers: Record<string, string> = {};
  const scheme = (api.versioningScheme ?? "").toLowerCase();
  if (api.version && scheme === "header" && api.versionHeaderName) headers[api.versionHeaderName] = api.version;
  if (api.version && scheme === "query" && api.versionQueryName) url.searchParams.set(api.versionQueryName, api.version);
  return { url: url.toString(), headers };
}

/** The active subscriptions whose scope covers an API: all APIs, the API itself, or one of its products. */
export function subscriptionsFor(api: ApiInfo, subscriptions: SubscriptionInfo[]): SubscriptionInfo[] {
  return subscriptions.filter(s => {
    if (s.state !== "active" || !s.key) return false;
    const scope = s.scope.replace(/^\/+/, "");
    if (scope === "all" || scope === "") return true;
    if (scope === `apis/${api.id}` || scope === `apis/${api.name}`) return true;
    const product = /^products\/(.+)$/.exec(scope)?.[1];
    return product !== undefined && api.products.includes(product);
  });
}

/** The label an operation shows: `GET /orders/{orderId}`. */
export function operationLabel(op: OperationInfo): string {
  return `${op.method} ${op.urlTemplate}`;
}

/** Folder names the policy file of an operation can be under, in the APIOps layout. */
export function operationPolicyCandidates(api: ApiInfo, op: OperationInfo): string[] {
  const apiFolders = [...new Set([api.name, api.id])];
  return apiFolders.flatMap(a => [...new Set([op.id, op.name])].map(o => `apis/${a}/operations/${o}/policy.xml`));
}

/**
 * The operation whose policy file is at `relativePath` under the artifacts folder, such as
 * `apis/shop/operations/get-order/policy.xml`. The reverse of operationPolicyCandidates.
 */
export function operationForPolicyFile(relativePath: string, apis: ApiInfo[]): { api: ApiInfo; op: OperationInfo } | undefined {
  const m = /^apis\/([^/]+)\/operations\/([^/]+)\/policy\.xml$/i.exec(relativePath.replace(/\\/g, "/").replace(/^\.?\//, ""));
  if (!m) return undefined;
  const [, apiFolder, opFolder] = m;
  for (const api of apis) {
    if (api.name !== apiFolder && api.id !== apiFolder) continue;
    const op = api.operations.find(o => o.id === opFolder || o.name === opFolder);
    if (op) return { api, op };
  }
  return undefined;
}

/** Whether policy XML has an expression, @(...) or @{...}. */
export function hasPolicyExpression(xml: string): boolean {
  return /@[({]/.test(xml);
}
