import { ApiInfo, OperationInfo, operationLabel, operationRequest, templateParams } from "./operations";

export interface HttpExportOptions {
  /** The gateway's URL, such as http://127.0.0.1:8080. */
  baseUrl: string;
  /** The subscription key to send, if any. */
  key?: string;
  /** A bearer token to send, if any. */
  token?: string;
  /** Values for template parameters by name, such as the ones last sent. Missing ones get "1". */
  params?: Record<string, string>;
  /** When the file was made, for its header comment. */
  now?: Date;
}

const BASE = "http://apim-local.invalid";
const placeholder = (name: string) => `__apimlocal_param_${variableName(name)}__`;
const placeholderPattern = /__apimlocal_param_([A-Za-z0-9_]+)__/g;

/** A name that works as a REST Client and Visual Studio .http variable. */
export function variableName(name: string): string {
  const cleaned = name.replace(/[^A-Za-z0-9_]/g, "_");
  return /^[A-Za-z_]/.test(cleaned) ? cleaned : `p_${cleaned}`;
}

/**
 * Operations as a `.http` file for the REST Client extension and Visual Studio. The gateway URL, the
 * subscription key, the token, and each template parameter are variables at the top, so you change
 * them in one place. Each request carries the API's version header or query parameter, and a
 * revision's route.
 */
export function operationsToHttpFile(api: ApiInfo, operations: OperationInfo[], options: HttpExportOptions): string {
  const keyHeader = api.subscriptionKeyHeaderName || "Ocp-Apim-Subscription-Key";
  const params = new Map<string, string>();
  for (const op of operations) {
    for (const name of templateParams(op.urlTemplate)) {
      if (!params.has(variableName(name))) params.set(variableName(name), options.params?.[name] || "1");
    }
  }
  const date = (options.now ?? new Date()).toISOString().slice(0, 10);
  const title = `${api.displayName}${api.isCurrent || !api.revision ? "" : `, revision ${api.revision}`}${api.version ? `, version ${api.version}` : ""}`;
  const lines = [
    `# ${title}: requests through APIM Local, exported ${date}.`,
    "# Send them with the REST Client extension, or open the file in Visual Studio.",
    `@baseUrl = ${options.baseUrl.replace(/\/+$/, "")}`,
  ];
  if (options.key) lines.push(`@subscriptionKey = ${options.key}`);
  if (options.token) {
    lines.push("# A dev token from the gateway. It expires; run APIM Local: Mint a Dev Token for a new one.");
    lines.push(`@token = ${options.token}`);
  }
  for (const [name, value] of params) lines.push(`@${name} = ${value}`);

  for (const op of operations) {
    const filled = Object.fromEntries(templateParams(op.urlTemplate).map(n => [n, placeholder(n)]));
    const { url, headers } = operationRequest(api, op, filled, BASE);
    const target = url.replace(BASE, "{{baseUrl}}").replace(placeholderPattern, "{{$1}}");
    lines.push("", `### ${operationLabel(op)}${op.name && op.name !== op.id ? ` · ${op.name}` : ""}`, `${op.method.toUpperCase()} ${target}`);
    for (const [k, v] of Object.entries(headers)) lines.push(`${k}: ${v}`);
    if (options.key && api.subscriptionRequired) lines.push(`${keyHeader}: {{subscriptionKey}}`);
    if (options.token) lines.push("Authorization: Bearer {{token}}");
    if (["POST", "PUT", "PATCH"].includes(op.method.toUpperCase())) lines.push("Content-Type: application/json", "", "{}");
  }
  return lines.join("\n") + "\n";
}
