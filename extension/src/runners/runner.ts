import { Mode } from "../core/settings";

/** Where a runner sends the gateway's output: the APIM Local output channel. */
export interface RunnerHost {
  log(line: string): void;
}

/** A gateway the extension can talk to: its base URL and, for gateways it started, the key it set. */
export interface Connection {
  baseUrl: string;
  key?: string;
  pid?: number;
  /** The container's ID, for gateways in Docker. */
  containerId?: string;
  /** For the output channel and the status bar tooltip, such as "the apim-local .NET tool". */
  description: string;
}

export interface ExitInfo {
  code: number | null;
  /** The gateway's last output lines, for showing why it stopped. */
  lastLines: string[];
}

/**
 * Runs or connects to a gateway. Local and Docker runners start one and own it; the attach runner
 * connects to one that's already running, and stopping it only disconnects.
 */
export interface Runner {
  readonly mode: Mode;
  /** Starts the gateway and resolves once it's listening. */
  start(): Promise<Connection>;
  /** Stops a gateway this runner started: a clean shutdown first, then a kill after 5 seconds. */
  stop(): Promise<void>;
  /** Called when a started gateway exits without stop(). */
  onUnexpectedExit?: (info: ExitInfo) => void;
}

export class StartError extends Error {
  constructor(message: string, readonly lastLines: string[] = []) {
    super(message);
    this.name = "StartError";
  }
}

/** Seconds to wait for a clean shutdown before killing the process or removing the container. */
export const STOP_GRACE_MS = 5000;
