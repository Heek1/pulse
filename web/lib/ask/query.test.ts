import { describe, expect, it } from "vitest";
import {
  askFromReading,
  askChips,
  askFromParams,
  askToParams,
  askTraceQuery,
  askWindowRange,
  DEFAULT_ASK,
  relativeWindow,
  validateAskQuery,
  windowLabel,
  windowLength,
  windowPhrase,
  withoutChip,
  type AskQuery,
} from "./query";

const HOUR = 3_600_000;
const DAY = 24 * HOUR;

describe("Ask Pulse windows", () => {
  it("reads relative windows up to the API's 92 days", () => {
    expect(windowLength("90m")).toBe(90 * 60_000);
    expect(windowLength("24h")).toBe(DAY);
    expect(windowLength("92d")).toBe(92 * DAY);
    expect(windowLength("93d")).toBeNull();
    expect(windowLength("0h")).toBeNull();
    expect(windowLength("today")).toBeNull();
    expect(relativeWindow(DAY)).toBe("24h");
    expect(relativeWindow(14 * DAY)).toBe("14d");
    expect(relativeWindow(90 * 60_000)).toBe("90m");
    expect(relativeWindow(93 * DAY)).toBeNull();
  });

  it("names them", () => {
    expect(windowLabel("1h")).toBe("Last hour");
    expect(windowLabel("24h")).toBe("Last 24 hours");
    expect(windowLabel("7d")).toBe("Last 7 days");
    expect(windowLabel("yesterday")).toBe("Yesterday");
    expect(windowLabel("last-week")).toBe("Last week");
    expect(windowPhrase("24h")).toBe("in the last 24 hours");
    expect(windowPhrase("1h")).toBe("in the last hour");
    expect(windowPhrase("yesterday")).toBe("yesterday");
    expect(windowPhrase("this-week")).toBe("this week");
  });

  it("turns calendar windows into local days and weeks starting on Monday", () => {
    // Thursday 3 December 2026, 15:30 in whatever time zone the tests run in.
    const now = new Date(2026, 11, 3, 15, 30).getTime();
    const at = (day: number, month = 11) => new Date(2026, month, day).toISOString();
    expect(askWindowRange("today", now)).toEqual({ from: at(3), to: new Date(now).toISOString() });
    expect(askWindowRange("yesterday", now)).toEqual({ from: at(2), to: at(3) });
    expect(askWindowRange("this-week", now)).toEqual({ from: at(30, 10), to: new Date(now).toISOString() });
    expect(askWindowRange("last-week", now)).toEqual({ from: at(23, 10), to: at(30, 10) });
    expect(askWindowRange("3h", now)).toEqual({ from: new Date(now - 3 * HOUR).toISOString(), to: new Date(now).toISOString() });

    // Just after midnight "today" is still a window the API accepts.
    const midnight = new Date(2026, 11, 3).getTime();
    expect(Date.parse(askWindowRange("today", midnight).to)).toBeGreaterThan(midnight);
  });
});

describe("the Ask Pulse schema", () => {
  it("accepts a complete query and fills in defaults", () => {
    const result = validateAskQuery({ window: "yesterday", status: "error", provider: "Google", sort: "slowest", tags: ["a", "a", "b"] });
    expect(result).toEqual({
      ok: true,
      query: { ...DEFAULT_ASK, window: "yesterday", status: "error", provider: "google", sort: "slowest", tags: ["a", "b"] },
    });
  });

  it("rejects unknown fields, wrong types and values outside the API's limits", () => {
    const result = validateAskQuery({
      sql: "DROP TABLE traces",
      window: "forever",
      status: "maybe",
      provider: "open ai; --",
      minDurationMs: 1.5,
      minCostUsd: -1,
      feedback: "maybe",
      limit: 101,
      tags: Array.from({ length: 11 }, (_, i) => `t${i}`),
      sort: "cheapest",
      answer: "chart",
      user: "",
      model: 4,
    });
    expect(result.ok).toBe(false);
    expect(result.ok ? [] : result.errors).toHaveLength(13);
    expect(validateAskQuery(null).ok).toBe(false);
    expect(validateAskQuery(["window", "24h"]).ok).toBe(false);
    expect(validateAskQuery({ name: "a\u0000b" }).ok).toBe(false);
  });

  it("checks a query a model read again, with its nulls at their defaults", () => {
    expect(askFromReading({ window: "7d", status: null, tags: ["a"], minCostUsd: 0.05, feedback: "down", sort: "costliest", answer: "list", limit: 20 })).toEqual({
      ...DEFAULT_ASK,
      window: "7d",
      tags: ["a"],
      minCostUsd: 0.05,
      feedback: "down",
      sort: "costliest",
    });
    expect(askFromReading({ window: "7d", where: "1=1" })).toBeNull();
    expect(askFromReading({ limit: 1000 })).toBeNull();
  });
});

describe("Ask Pulse queries in the address", () => {
  const query: AskQuery = {
    ...DEFAULT_ASK,
    window: "yesterday",
    status: "error",
    provider: "google",
    tags: ["support", "beta"],
    minDurationMs: 2_000,
    minCostUsd: 0.05,
    feedback: "down",
    sort: "slowest",
  };

  it("round-trips without defaults, the question first", () => {
    const params = askToParams(query, " slowest gemini ");
    expect(params.toString()).toBe(
      "q=slowest+gemini&window=yesterday&status=error&provider=google&tag=support&tag=beta&minDurationMs=2000&minCostUsd=0.05&feedback=down&sort=slowest",
    );
    expect(askFromParams(params)).toEqual(query);
    expect(askToParams(DEFAULT_ASK).toString()).toBe("");
  });

  it("leaves out what does not pass its check", () => {
    const params = new URLSearchParams("window=1y&status=bad&minDurationMs=-5&minCostUsd=lots&feedback=maybe&limit=0&sort=cheapest&user=%20&model=gpt-5");
    expect(askFromParams(params)).toEqual({ ...DEFAULT_ASK, tags: [], model: "gpt-5" });
  });

  it("becomes a traces API request", () => {
    expect(askTraceQuery(query, { from: "a", to: "b" })).toEqual({
      from: "a",
      to: "b",
      status: "error",
      provider: "google",
      model: undefined,
      user: undefined,
      session: undefined,
      name: undefined,
      tags: ["support", "beta"],
      minDurationMs: 2_000,
      minCostUsd: 0.05,
      feedback: "down",
      sort: "slowest",
      limit: 20,
    });
    expect(askTraceQuery(DEFAULT_ASK, { from: "a", to: "b" }).sort).toBeUndefined();
  });
});

describe("Ask Pulse chips", () => {
  it("shows each filter, and each can be taken away", () => {
    const query: AskQuery = { ...DEFAULT_ASK, status: "error", user: "u-1", tags: ["a", "b"], minDurationMs: 2_000, minCostUsd: 0.05, feedback: "down" };
    expect(askChips(query).map((chip) => chip.label)).toEqual([
      "Failed",
      "User: u-1",
      "Tag: a",
      "Tag: b",
      "Took 2.00 s or longer",
      "Cost $0.05 or more",
      "Rated not helpful",
    ]);
    expect(withoutChip(query, "tag:a").tags).toEqual(["b"]);
    expect(withoutChip(query, "status").status).toBeUndefined();
    expect(withoutChip(query, "minCostUsd")).not.toHaveProperty("minCostUsd");
    expect(withoutChip(query, "feedback").feedback).toBeUndefined();
    expect(askChips(DEFAULT_ASK)).toEqual([]);
  });
});
