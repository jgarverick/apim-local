/**
 * The gateway returns an effective policy with a `__source="file:line"` attribute on each element. The
 * virtual document shows the XML without them, and keeps each line's source for decorations and Go to
 * Definition. A line without its own element (a closing tag or text) has no source.
 */
export interface EffectivePolicyDocument {
  text: string;
  /** The source reference for each line of `text`, by 0-based line number. */
  sources: (string | undefined)[];
}

const SOURCE_ATTR = /\s__source="([^"]*)"/;
const SOURCE_ATTR_GLOBAL = /\s__source="[^"]*"/g;

export function parseEffectivePolicy(xml: string): EffectivePolicyDocument {
  const lines = xml.replace(/\r\n/g, "\n").replace(/\n$/, "").split("\n");
  const sources = lines.map(l => {
    const m = SOURCE_ATTR.exec(l);
    return m ? decode(m[1]) : undefined;
  });
  return { text: lines.map(l => l.replace(SOURCE_ATTR_GLOBAL, "")).join("\n") + "\n", sources };
}

function decode(value: string): string {
  return value.replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&amp;/g, "&");
}

/**
 * The virtual document's path: `/<api>/<operation> (effective).xml`, so its tab reads
 * `get-order (effective).xml` and doesn't look like a file in the repository. The product goes in the query.
 */
export function policyUriPath(api: string, operation: string): string {
  return `/${encodeURIComponent(api)}/${encodeURIComponent(operation)} (effective).xml`;
}

export function parsePolicyUriPath(uriPath: string): { api: string; operation: string } | undefined {
  const m = /^\/([^/]+)\/([^/]+?)(?: \(effective\))?(?:\.xml)?$/.exec(uriPath);
  return m ? { api: decodeURIComponent(m[1]), operation: decodeURIComponent(m[2]) } : undefined;
}
