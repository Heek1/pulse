import { describe, expect, it } from "vitest";
import type { DeadLetter, DeadLetterPage } from "./api/types";
import { batchContents, deleteAllText, errorPreview, gaveUp, notKeptText, retriedText } from "./deadLetters";

const NOW = Date.parse("2026-12-10T12:00:00Z");

const letter = (changes: Partial<DeadLetter> = {}): DeadLetter => ({
  id: "d1",
  failedAt: "2026-12-10T10:00:00Z",
  receivedAt: "2026-12-10T09:57:00Z",
  expiresAt: "2026-12-17T09:57:00Z",
  error: "PostgresException: 22P05: unsupported Unicode escape sequence",
  failures: 3,
  spans: 7,
  traces: 1,
  spanNames: ["answer_ticket"],
  ...changes,
});

const page = (changes: Partial<DeadLetterPage> = {}): DeadLetterPage => ({
  items: [letter()],
  next: null,
  total: 1,
  notKept: 0,
  lastNotKeptAt: null,
  limit: 1000,
  ...changes,
});

describe("a failed batch", () => {
  it("says what was in it, or that it could not be read", () => {
    expect(batchContents(letter())).toBe("7 spans in 1 trace");
    expect(batchContents(letter({ spans: 1, traces: 2 }))).toBe("1 span in 2 traces");
    expect(batchContents(letter({ receivedAt: null, spans: 0, traces: 0 }))).toBe("Unreadable batch");
  });

  it("says why Pulse stopped trying", () => {
    expect(gaveUp(letter())).toBe("Failed 3 times");
    expect(gaveUp(letter({ failures: 0 }))).toBe("Could not be read, so it was not retried");
  });

  it("shows a long error's start, cut at a word", () => {
    expect(errorPreview("short")).toBeNull();
    expect(errorPreview("one two three four five", 12)).toBe("one two…");
    expect(errorPreview("abcdefghijklmnop", 10)).toBe("abcdefghij…");
  });
});

describe("after a retry", () => {
  it("says the batch went back", () => {
    expect(retriedText({ retried: 1, remaining: 4 }, false)).toBe(
      "The batch went back to be stored. It shows up in Traces in a few seconds, or here again if it fails.",
    );
  });

  it("says how many went back, and how many wait because Pulse got busy", () => {
    expect(retriedText({ retried: 12, remaining: 0 }, true)).toBe(
      "12 batches went back to be stored. They show up in Traces in a few seconds, or here again if they fail.",
    );
    expect(retriedText({ retried: 1, remaining: 1 }, true)).toBe(
      "1 batch went back to be stored. Pulse got busy, so 1 is still here: retry it in a minute.",
    );
    expect(retriedText({ retried: 1500, remaining: 30 }, true)).toBe(
      "1,500 batches went back to be stored. Pulse got busy, so 30 are still here: retry them in a minute.",
    );
  });
});

describe("the limit", () => {
  it("says nothing until batches were only counted", () => {
    expect(notKeptText(page(), NOW)).toBeNull();
  });

  it("says how many were only counted, and when the last failed", () => {
    expect(notKeptText(page({ notKept: 1, lastNotKeptAt: "2026-12-10T09:00:00Z" }), NOW)).toBe(
      "1 more batch failed after the first 1,000 and was only counted, not kept, the last 3 h ago. Retry or delete the ones here to make room.",
    );
    expect(notKeptText(page({ notKept: 2400, lastNotKeptAt: null }), NOW)).toBe(
      "2,400 more batches failed after the first 1,000 and were only counted, not kept. Retry or delete the ones here to make room.",
    );
  });
});

describe("deleting all", () => {
  it("says what goes, and that the count of those not kept starts again", () => {
    expect(deleteAllText(page())).toBe("The batch here is deleted for good; its spans were never stored. This is recorded in the audit log.");
    expect(deleteAllText(page({ total: 3, notKept: 7 }))).toBe(
      "The 3 batches here are deleted for good; their spans were never stored. The count of 7 not kept starts again from zero. This is recorded in the audit log.",
    );
    expect(deleteAllText(page({ items: [], total: 0, notKept: 7 }))).toBe(
      "The count of 7 not kept starts again from zero. This is recorded in the audit log.",
    );
  });
});
