import * as fs from "fs";
import * as path from "path";

export interface Snippet { prefix: string[]; description: string; body: string[] }

/** The extension's policy snippets, by name. */
export function loadSnippets(): Record<string, Snippet> {
  // out/test/snippetText.js → the extension folder is two levels up.
  const file = path.resolve(__dirname, "..", "..", "snippets", "policies.code-snippets");
  return JSON.parse(fs.readFileSync(file, "utf8")) as Record<string, Snippet>;
}

/**
 * The text a snippet inserts when you accept every default: placeholders take their default text,
 * choices take their first option, tab stops are empty, and escapes resolve. Covers the snippet
 * syntax these snippets use; nested placeholders aren't supported.
 */
export function expand(body: string[]): string {
  const text = body.join("\n");
  let out = "";
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    if (ch === "\\" && i + 1 < text.length && "$}\\".includes(text[i + 1])) {
      out += text[++i];
    } else if (ch === "$") {
      const rest = text.slice(i);
      const simple = /^\$(\d+)/.exec(rest) ?? /^\$\{(\d+)\}/.exec(rest);
      const choice = /^\$\{\d+\|([^,|]*)[^|]*\|\}/.exec(rest);
      if (choice) {
        out += choice[1];
        i += choice[0].length - 1;
      } else if (simple) {
        i += simple[0].length - 1;
      } else if (/^\$\{\d+:/.test(rest)) {
        // A placeholder: copy its default up to the unescaped closing brace.
        let j = rest.indexOf(":") + 1;
        let value = "";
        while (j < rest.length && rest[j] !== "}") {
          if (rest[j] === "\\" && j + 1 < rest.length && "$}\\".includes(rest[j + 1])) j++;
          value += rest[j++];
        }
        out += value;
        i += j;
      } else {
        out += ch;
      }
    } else {
      out += ch;
    }
  }
  return out;
}
