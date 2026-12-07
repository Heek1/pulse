import { randomBytes } from "node:crypto";

/** W3C trace-context identifiers: random, lowercase hex, never all zeros. */
function randomId(bytes: number): string {
  for (;;) {
    const value = randomBytes(bytes).toString("hex");
    if (/[^0]/.test(value)) {
      return value;
    }
  }
}

/** A 16-byte trace id as 32 hex characters. */
export const newTraceId = (): string => randomId(16);

/** An 8-byte span id as 16 hex characters. */
export const newSpanId = (): string => randomId(8);
