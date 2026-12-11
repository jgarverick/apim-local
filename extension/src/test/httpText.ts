/** A request read from a .http file, with its variables resolved. */
export interface HttpRequest { method: string; url: string; headers: [string, string][]; body?: string }

/**
 * Reads a .http file the way the REST Client extension does, for the subset APIM Local writes:
 * `@name = value` variables, `###` separators, `#` comments, a request line, headers, a blank line,
 * and a body. `{{name}}` resolves from the file's variables.
 */
export function parseHttpFile(text: string): HttpRequest[] {
  const vars = new Map<string, string>();
  const resolve = (s: string) => s.replace(/\{\{([A-Za-z0-9_]+)\}\}/g, (m, n: string) => {
    if (!vars.has(n)) throw new Error(`The .http file uses {{${n}}}, which it doesn't define.`);
    return vars.get(n)!;
  });
  const blocks: string[][] = [[]];
  for (const line of text.split(/\r?\n/)) {
    if (line.startsWith("###")) blocks.push([]);
    else blocks[blocks.length - 1].push(line);
  }
  const requests: HttpRequest[] = [];
  for (const block of blocks) {
    let i = 0;
    for (; i < block.length; i++) {
      const line = block[i];
      const v = /^@([A-Za-z0-9_]+)\s*=\s*(.*)$/.exec(line);
      if (v) { vars.set(v[1], resolve(v[2].trim())); continue; }
      if (line.trim() === "" || line.startsWith("#") || line.startsWith("//")) continue;
      break;
    }
    if (i >= block.length) continue;
    const [method, ...rest] = block[i++].trim().split(/\s+/);
    const url = resolve(rest.join(" ").replace(/\s+HTTP\/[\d.]+$/, ""));
    const headers: [string, string][] = [];
    for (; i < block.length && block[i].trim() !== ""; i++) {
      const at = block[i].indexOf(":");
      headers.push([block[i].slice(0, at).trim(), resolve(block[i].slice(at + 1).trim())]);
    }
    const body = block.slice(i + 1).join("\n").replace(/\s+$/, "");
    requests.push({ method, url, headers, body: body ? resolve(body) : undefined });
  }
  return requests;
}
