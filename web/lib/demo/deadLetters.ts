/**
 * The demo project's failed batches (docs/decisions/0041): two batches the
 * workers tried three times and could not store, as the API lists them,
 * without their content. They stay the same distance behind the demo's clock.
 */
import type { DeadLetter, DeadLetterPage } from "../api/types";
import { DAY_MS, HOUR_MS, MINUTE_MS } from "./simulator";

/** The demo project keeps traces for 30 days, so a failed batch is kept the full 7. */
const KEEP_MS = 7 * DAY_MS;
/** Three tries about a minute apart. */
const TRYING_MS = 3 * MINUTE_MS;
export const DEMO_DEAD_LETTER_LIMIT = 1000;

const FAILED: readonly (Omit<DeadLetter, "failedAt" | "receivedAt" | "expiresAt" | "failures"> & { agoMs: number })[] = [
  {
    id: "demo-dead-letter-unicode",
    agoMs: 2 * HOUR_MS + 14 * MINUTE_MS,
    error: "PostgresException: 22P05: unsupported Unicode escape sequence",
    spans: 7,
    traces: 1,
    spanNames: ["answer_ticket", "retrieve_context", "search_help_center", "rerank", "draft_answer"],
  },
  {
    id: "demo-dead-letter-overflow",
    agoMs: DAY_MS + 5 * HOUR_MS + 41 * MINUTE_MS,
    error: "PostgresException: 22003: numeric field overflow",
    spans: 3,
    traces: 1,
    spanNames: ["translate_reply", "translate"],
  },
];

const iso = (ms: number) => new Date(ms).toISOString();

/** The demo's failed batches at `now`, newest first, all on one page. */
export function demoDeadLetters(now: number): DeadLetterPage {
  const minute = Math.floor(now / MINUTE_MS) * MINUTE_MS;
  const items = FAILED.map(({ agoMs, ...letter }): DeadLetter => {
    const failedAt = minute - agoMs;
    const receivedAt = failedAt - TRYING_MS;
    return { ...letter, failedAt: iso(failedAt), receivedAt: iso(receivedAt), expiresAt: iso(receivedAt + KEEP_MS), failures: 3 };
  });

  return { items, next: null, total: items.length, notKept: 0, lastNotKeptAt: null, limit: DEMO_DEAD_LETTER_LIMIT };
}
