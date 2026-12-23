import { AspireGateway } from "../core/aspire";
import { GatewayClient } from "../core/client";
import { Connection, Runner } from "./runner";

/** Connects to a gateway that's already running. Stopping only disconnects; the gateway keeps running. */
export class AttachRunner implements Runner {
  readonly mode = "attach" as const;

  /** `aspire` is the gateway's entry when an Aspire AppHost started it, which says what container it's in. */
  constructor(private readonly url: string, private readonly key?: string, private readonly aspire?: AspireGateway) {}

  async start(): Promise<Connection> {
    const client = new GatewayClient(this.url, this.key, 5000, this.aspire !== undefined);
    const info = await client.info();
    return {
      baseUrl: client.baseUrl,
      key: this.key,
      pid: info.processId,
      containerId: this.aspire?.containerId,
      description: this.aspire ? `${this.aspire.name} in Aspire` : info.inContainer ? `a container at ${client.baseUrl}` : `process ${info.processId} at ${client.baseUrl}`,
    };
  }

  async stop(): Promise<void> {
    // Nothing to stop: the gateway belongs to whoever started it.
  }
}
