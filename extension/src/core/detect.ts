import { GatewayInfo, KEY_HEADER } from "./client";

export type Probe =
  /** An apim-local gateway answered. */
  | { kind: "gateway"; info: GatewayInfo }
  /** An apim-local gateway answered but wants a management key. */
  | { kind: "needs-key" }
  /** Something else is using the port. */
  | { kind: "other"; status?: number }
  /** Nothing is listening. */
  | { kind: "none" };

/**
 * Checks what answers at a base URL, so the extension can offer to attach to an existing gateway
 * instead of starting a second one, or pick another port when something else holds this one.
 */
export async function probe(baseUrl: string, key?: string, timeoutMs = 1500): Promise<Probe> {
  let res: Response;
  try {
    res = await fetch(baseUrl.replace(/\/+$/, "") + "/_local/api/info", {
      headers: key ? { [KEY_HEADER]: key } : {},
      // The key goes only to the address it was given for, so a redirect is an error.
      redirect: "error",
      signal: AbortSignal.timeout(timeoutMs),
    });
  } catch (err) {
    const code = (err as { cause?: { code?: string } }).cause?.code;
    // Refused or unreachable means the port is free. A timeout means something holds it without answering.
    return code === "ECONNREFUSED" || code === "ENOTFOUND" || code === "EADDRNOTAVAIL" ? { kind: "none" } : { kind: "other" };
  }
  const text = await res.text().catch(() => "");
  if (res.status === 401 && /management key/i.test(text)) return { kind: "needs-key" };
  if (res.ok) {
    try {
      const info = JSON.parse(text) as GatewayInfo;
      if (info?.name === "apim-local") return { kind: "gateway", info };
    } catch { /* Not JSON: some other server. */ }
  }
  return { kind: "other", status: res.status };
}
