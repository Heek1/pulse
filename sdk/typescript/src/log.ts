import { shared } from "./shared.js";

/** Where the SDK reports its own problems. Nothing the SDK does throws into the application. */
export interface Logger {
  warn(message: string): void;
  debug?(message: string): void;
}

const consoleLogger: Logger = {
  warn: (message) => console.warn(message),
  ...(process.env.PULSE_DEBUG ? { debug: (message: string) => console.debug(message) } : {}),
};

const current = shared("log", () => ({ logger: consoleLogger }));

/** Sends the SDK's messages to `logger`; `undefined` restores the console. */
export function setLogger(logger: Logger | undefined): void {
  current.logger = logger ?? consoleLogger;
}

export function describeError(error: unknown): string {
  return error instanceof Error ? `${error.name}: ${error.message}` : String(error);
}

export const log = {
  warn(message: string, error?: unknown): void {
    try {
      current.logger.warn(`pulse: ${message}${error === undefined ? "" : ` (${describeError(error)})`}`);
    } catch {
      // A logger that fails must not take the application with it.
    }
  },
  debug(message: string): void {
    try {
      current.logger.debug?.(`pulse: ${message}`);
    } catch {
      // As above.
    }
  },
};
