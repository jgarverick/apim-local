/** The management API contract versions (the gateway's `apiVersion`) this extension works with. */
export const SUPPORTED_API_VERSIONS = { min: 1, max: 1 } as const;

export type VersionCheck = { ok: true } | { ok: false; message: string };

/**
 * Checks a gateway's `apiVersion` from `/_local/api/info`. A gateway too old for the extension needs an
 * update; one too new needs a newer extension. Either way, the extension stops before views break.
 */
export function checkApiVersion(apiVersion: unknown, gatewayVersion?: string): VersionCheck {
  const { min, max } = SUPPORTED_API_VERSIONS;
  const which = gatewayVersion ? `apim-local ${gatewayVersion.split("+")[0]}` : "This gateway";
  if (typeof apiVersion !== "number" || !Number.isInteger(apiVersion)) {
    return {
      ok: false,
      message: `${which} doesn't report a management API version, so it's older than this extension supports. Update the gateway to a version with /_local/api/info.`,
    };
  }
  if (apiVersion < min) {
    return {
      ok: false,
      message: `${which} uses management API version ${apiVersion}, and this extension needs ${min === max ? min : `${min} to ${max}`}. Update the gateway.`,
    };
  }
  if (apiVersion > max) {
    return {
      ok: false,
      message: `${which} uses management API version ${apiVersion}, which is newer than this extension supports (${min === max ? max : `${min} to ${max}`}). Update the APIM Local extension.`,
    };
  }
  return { ok: true };
}
