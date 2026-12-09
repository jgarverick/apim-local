/** The line the gateway prints once it's listening: `APIM-LOCAL-READY {"url":...,"pid":...}`. */
export interface ReadyInfo {
  url: string;
  urls: string[];
  pid: number;
  apiVersion: number;
  configLoaded: boolean;
}

const PREFIX = "APIM-LOCAL-READY ";

/** Returns the ready details if the line is the gateway's ready line, otherwise undefined. */
export function parseReadyLine(line: string): ReadyInfo | undefined {
  const at = line.indexOf(PREFIX);
  if (at === -1) return undefined;
  try {
    const value = JSON.parse(line.slice(at + PREFIX.length).trim()) as Partial<ReadyInfo>;
    if (typeof value.url !== "string") return undefined;
    return {
      url: value.url,
      urls: Array.isArray(value.urls) ? value.urls : [value.url],
      pid: typeof value.pid === "number" ? value.pid : 0,
      apiVersion: typeof value.apiVersion === "number" ? value.apiVersion : 0,
      configLoaded: value.configLoaded === true,
    };
  } catch {
    return undefined;
  }
}

/** Splits streamed output into whole lines, keeping a partial last line for the next chunk. */
export class LineSplitter {
  private partial = "";

  push(chunk: string): string[] {
    const text = this.partial + chunk;
    const lines = text.split(/\r?\n/);
    this.partial = lines.pop() ?? "";
    return lines;
  }

  flush(): string[] {
    const rest = this.partial;
    this.partial = "";
    return rest ? [rest] : [];
  }
}

/** Keeps the last lines of output, for showing why a gateway stopped. */
export class RecentLines {
  private readonly lines: string[] = [];
  constructor(private readonly max = 40) {}

  add(line: string): void {
    this.lines.push(line);
    if (this.lines.length > this.max) this.lines.shift();
  }

  get(): string[] {
    return [...this.lines];
  }
}
