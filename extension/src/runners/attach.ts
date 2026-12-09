import { GatewayClient } from "../core/client";
import { Connection, Runner } from "./runner";

/** Connects to a gateway that's already running. Stopping only disconnects; the gateway keeps running. */
export class AttachRunner implements Runner {
  readonly mode = "attach" as const;

  constructor(private readonly url: string, private readonly key?: string) {}

  async start(): Promise<Connection> {
    const client = new GatewayClient(this.url, this.key, 5000);
    const info = await client.info();
    return {
      baseUrl: client.baseUrl,
      key: this.key,
      pid: info.processId,
      description: info.inContainer ? `a container at ${client.baseUrl}` : `process ${info.processId} at ${client.baseUrl}`,
    };
  }

  async stop(): Promise<void> {
    // Nothing to stop: the gateway belongs to whoever started it.
  }
}
