/**
 * Parses a text/event-stream body as it arrives. Feed it chunks of text in any size; it returns the
 * complete events each chunk finishes. Follows the HTML server-sent events rules that the gateway uses:
 * `event:` and `data:` fields, multi-line data, `:` comments (the gateway's keep-alive pings), and
 * CR, LF, or CRLF line endings.
 */
export interface ServerSentEvent {
  event: string;
  data: string;
  id?: string;
  retry?: number;
}

export class SseParser {
  private buffer = "";
  private event = "";
  private data: string[] = [];
  private id: string | undefined;
  private retry: number | undefined;

  feed(chunk: string): ServerSentEvent[] {
    this.buffer += chunk;
    const events: ServerSentEvent[] = [];

    for (;;) {
      const match = /\r\n|\r|\n/.exec(this.buffer);
      if (!match) break;
      // A CR at the very end may be the first half of a CRLF split across chunks: wait for more.
      if (match[0] === "\r" && match.index === this.buffer.length - 1) break;

      const line = this.buffer.slice(0, match.index);
      this.buffer = this.buffer.slice(match.index + match[0].length);

      if (line === "") {
        if (this.data.length > 0) {
          events.push({ event: this.event || "message", data: this.data.join("\n"), id: this.id, retry: this.retry });
        }
        this.event = "";
        this.data = [];
        this.retry = undefined;
        continue;
      }
      if (line.startsWith(":")) continue;

      const colon = line.indexOf(":");
      const field = colon === -1 ? line : line.slice(0, colon);
      let value = colon === -1 ? "" : line.slice(colon + 1);
      if (value.startsWith(" ")) value = value.slice(1);

      switch (field) {
        case "event": this.event = value; break;
        case "data": this.data.push(value); break;
        case "id": this.id = value; break;
        case "retry": if (/^\d+$/.test(value)) this.retry = Number(value); break;
      }
    }
    return events;
  }
}
