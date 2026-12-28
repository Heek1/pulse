/** The client `init` configured. */

import { Client } from "./client.js";
import { resolveConfig } from "./config.js";
import { shared } from "./shared.js";
import type { Tracer } from "./tracer.js";

const active = shared("active", () => ({ client: new Client(resolveConfig({ enabled: false }, {})), exitHook: false }));

export function activeClient(): Client {
  return active.client;
}

export function activeTracer(): Tracer {
  return active.client.tracer;
}

/** Makes `client` the active one and returns the one it replaces. */
export function activate(client: Client): Client {
  const previous = active.client;
  active.client = client;
  if (!active.exitHook) {
    active.exitHook = true;
    // Sends what is queued when the event loop runs dry. Call shutdown() yourself
    // before process.exit() or on a signal: neither fires this event.
    process.once("beforeExit", () => void active.client.shutdown());
  }

  return previous;
}
