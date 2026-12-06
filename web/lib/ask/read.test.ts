import { describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api/client";
import type { PulseApi } from "@/lib/api/source";
import type { AskReading } from "@/lib/api/types";
import { MAX_NOTE, readerFromParams, readerParams, readQuestion, unreadReason } from "./read";
import { DEFAULT_ASK } from "./query";

const MODELS = [{ provider: "openai", model: "gpt-4.1-mini" }];

function fakeApi(answer: () => Promise<AskReading>) {
  return { ask: vi.fn<PulseApi["ask"]>(() => answer()) };
}

const reading = (query: Record<string, unknown>, unsupported: string | null = null): AskReading => ({
  query,
  unsupported,
  model: "claude-opus-5-5",
});

describe("reading a question", () => {
  it("uses the rules when there is no model, and never calls the API", async () => {
    const api = fakeApi(() => Promise.reject(new Error("not called")));

    const read = await readQuestion(api, "p1", "failed gpt-4.1-mini calls today", null, MODELS, new AbortController().signal);

    expect(api.ask).not.toHaveBeenCalled();
    expect(read.query).toMatchObject({ window: "today", status: "error", model: "gpt-4.1-mini" });
    expect(read.params).toEqual({});
    expect(read.notice).toBeNull();
  });

  it("takes Claude's query, with nulls left at their defaults, and keeps what it could not use", async () => {
    const api = fakeApi(async () =>
      reading(
        { window: "7d", status: "error", provider: "openai", model: null, user: null, tags: ["beta"], sort: "slowest", answer: "list", limit: 5 },
        "  by weekday ",
      ),
    );

    const read = await readQuestion(api, "p1", "slowest failures this week by weekday", "claude-opus-5-5", MODELS, new AbortController().signal);

    expect(api.ask).toHaveBeenCalledWith("p1", "slowest failures this week by weekday", expect.any(AbortSignal));
    expect(read.query).toEqual({ ...DEFAULT_ASK, window: "7d", status: "error", provider: "openai", tags: ["beta"], sort: "slowest", limit: 5 });
    expect(read.params).toEqual({ read: "model", note: "by weekday" });
    expect(read.notice).toBeNull();
  });

  it("falls back to the rules, and says why, when Claude cannot read the question", async () => {
    const cases: [() => Promise<AskReading>, string][] = [
      [() => Promise.reject(new ApiError(429, "rate_limited", "Too many questions.")), "Claude has had too many questions this minute"],
      [() => Promise.reject(new ApiError(422, "ask_model_declined", "Declined.")), "Claude declined this question"],
      [() => Promise.reject(new ApiError(502, "ask_model_failed", "Failed.")), "Claude did not answer"],
      [() => Promise.reject(new ApiError(404, "ask_model_off", "Off.")), "No model reads questions any more"],
      [() => Promise.reject(new TypeError("Failed to fetch")), "Claude could not be reached"],
      [async () => reading({ window: "365d" }), "Claude's answer was not a query Pulse can run"],
      [async () => reading({ window: "24h", sql: "DROP TABLE traces" }), "Claude's answer was not a query Pulse can run"],
    ];

    for (const [answer, reason] of cases) {
      const read = await readQuestion(fakeApi(answer), "p1", "errors today", "claude-opus-5-5", MODELS, new AbortController().signal);

      expect(read.query).toMatchObject({ window: "today", status: "error" });
      expect(read.params).toEqual({});
      expect(read.notice).toBe(`${reason}, so Pulse's own rules read it.`);
    }
  });

  it("rejects when a newer question cancels it", async () => {
    const controller = new AbortController();
    const api = fakeApi(() => {
      controller.abort();
      return Promise.reject(new DOMException("Aborted", "AbortError"));
    });

    await expect(readQuestion(api, "p1", "errors", "claude-opus-5-5", MODELS, controller.signal)).rejects.toThrow();
  });
});

describe("the reader in the address", () => {
  it("reads who read the question and a short note", () => {
    expect(readerFromParams(new URLSearchParams("q=errors"))).toEqual({ byModel: false, note: null });
    expect(readerFromParams(new URLSearchParams("read=model"))).toEqual({ byModel: true, note: null });
    expect(readerFromParams(new URLSearchParams("read=model&note=+by+weekday+"))).toEqual({ byModel: true, note: "by weekday" });
    expect(readerFromParams(new URLSearchParams("note=by+weekday"))).toEqual({ byModel: false, note: null });
    expect(readerFromParams(new URLSearchParams(`read=model&note=${"x".repeat(500)}`)).note).toHaveLength(MAX_NOTE);
  });

  it("writes them back", () => {
    expect(readerParams({ byModel: false, note: "ignored" })).toEqual({});
    expect(readerParams({ byModel: true, note: null })).toEqual({ read: "model" });
    expect(readerParams({ byModel: true, note: "by weekday" })).toEqual({ read: "model", note: "by weekday" });
    expect(unreadReason(new ApiError(400, "validation_failed", "Bad."))).toBe("Claude did not answer");
  });
});
