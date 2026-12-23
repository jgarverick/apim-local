import { ServerSentEvent, SseParser } from "./sse";

export interface BackoffOptions {
  initialMs: number;
  maxMs: number;
}

export const DEFAULT_BACKOFF: BackoffOptions = { initialMs: 500, maxMs: 10000 };

/** The wait before reconnect attempt `attempt` (0-based): doubles from initialMs up to maxMs. */
export function backoffDelay(attempt: number, options: BackoffOptions = DEFAULT_BACKOFF): number {
  return Math.min(options.maxMs, options.initialMs * 2 ** Math.max(0, attempt));
}

export interface EventStreamHandlers {
  onEvent(event: ServerSentEvent): void;
  /** Called with true once the stream is open, and with false when it drops. */
  onConnection?(connected: boolean): void;
}

/**
 * Reads the gateway's `/_local/api/events` stream and reconnects with backoff when it drops, until
 * `close()` is called. The backoff resets once a connection opens.
 */
export class EventStream {
  private readonly abort = new AbortController();
  private closed = false;
  private attempt = 0;
  private connected = false;

  constructor(
    private readonly url: string,
    private readonly headers: Record<string, string>,
    private readonly handlers: EventStreamHandlers,
    private readonly backoff: BackoffOptions = DEFAULT_BACKOFF,
  ) {}

  /** Starts reading. Returns at once; events arrive through the handlers. */
  start(): void {
    void this.loop();
  }

  close(): void {
    this.closed = true;
    this.abort.abort();
  }

  get isConnected(): boolean {
    return this.connected;
  }

  private setConnected(value: boolean): void {
    if (this.connected === value) return;
    this.connected = value;
    this.handlers.onConnection?.(value);
  }

  private async loop(): Promise<void> {
    while (!this.closed) {
      try {
        const res = await fetch(this.url, {
          headers: { ...this.headers, Accept: "text/event-stream" },
          // The key goes only to the address it was given for, so a redirect is an error.
          redirect: "error",
          signal: this.abort.signal,
        });
        if (!res.ok || !res.body) throw new Error(`The event stream returned ${res.status}.`);
        this.attempt = 0;
        this.setConnected(true);

        const parser = new SseParser();
        const decoder = new TextDecoder();
        const reader = res.body.getReader();
        for (;;) {
          const { value, done } = await reader.read();
          if (done) break;
          for (const event of parser.feed(decoder.decode(value, { stream: true }))) this.handlers.onEvent(event);
        }
      } catch {
        // Dropped, refused, or closed: reconnect below unless close() was called.
      }
      this.setConnected(false);
      if (this.closed) return;
      await sleep(backoffDelay(this.attempt++, this.backoff), this.abort.signal);
    }
  }
}

export function sleep(ms: number, signal: AbortSignal): Promise<void> {
  if (signal.aborted) return Promise.resolve();
  return new Promise(resolve => {
    const finish = () => {
      clearTimeout(timer);
      signal.removeEventListener("abort", onAbort);
      resolve();
    };
    const onAbort = () => finish();
    const timer = setTimeout(finish, ms);
    signal.addEventListener("abort", onAbort, { once: true });
    if (signal.aborted) finish();
  });
}
