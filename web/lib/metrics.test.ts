import { describe, expect, it } from "vitest";
import type { CallStats, ModelMetrics } from "./api/types";
import {
  bucketGrid,
  chartedModels,
  errorRate,
  formatBucket,
  formatDurationTick,
  formatPercent,
  formatTick,
  modelsViewFromParams,
  modelsViewToParams,
  niceTicks,
  selectedModel,
  timeTicks,
} from "./metrics";

const stats = (calls: number, errors = 0): CallStats => ({
  calls,
  errors,
  inputTokens: 0,
  outputTokens: 0,
  costUsd: 0,
  avgMs: null,
  p50Ms: null,
  p95Ms: null,
});

const HOUR = 3_600_000;

describe("bucketGrid", () => {
  it("fills the buckets the API leaves out", () => {
    const grid = bucketGrid("2026-12-04T10:00:00Z", "2026-12-04T14:00:00Z", "1h", [
      { at: "2026-12-04T11:00:00Z", stats: stats(3) },
      { at: "2026-12-04T13:00:00Z", stats: stats(1) },
    ]);
    expect(grid.map((b) => new Date(b.at).toISOString().slice(11, 16))).toEqual(["10:00", "11:00", "12:00", "13:00"]);
    expect(grid.map((b) => b.stats?.calls ?? null)).toEqual([null, 3, null, 1]);
  });

  it("starts at the bucket that holds the window's first instant", () => {
    const grid = bucketGrid("2026-12-04T10:07:30Z", "2026-12-04T10:40:00Z", "15m", []);
    expect(grid.map((b) => new Date(b.at).toISOString().slice(11, 16))).toEqual(["10:00", "10:15", "10:30"]);
  });

  it("counts whole days from the API's origin, not from the window", () => {
    const grid = bucketGrid("2026-12-01T05:00:00Z", "2026-12-03T00:00:00Z", "1d", []);
    expect(grid.map((b) => new Date(b.at).toISOString().slice(0, 10))).toEqual(["2026-12-01", "2026-12-02"]);
  });
});

describe("chartedModels and errorRate", () => {
  it("keeps only the models that came with a series", () => {
    const metrics = {
      models: [
        { provider: "openai", model: "a", totals: stats(2), series: [{ at: "2026-12-04T10:00:00Z", stats: stats(2) }] },
        { provider: "openai", model: "b", totals: stats(1), series: [] },
      ],
    } as unknown as ModelMetrics;
    expect(chartedModels(metrics).map((m) => m.model)).toEqual(["a"]);
  });

  it("is zero without calls", () => {
    expect(errorRate(stats(0))).toBe(0);
    expect(errorRate(stats(8, 2))).toBe(0.25);
  });
});

describe("the Models page view", () => {
  it("reads the range, model and provider, and drops what is unknown", () => {
    expect(modelsViewFromParams(new URLSearchParams("range=7d&model=gpt-4.1&provider=openai"))).toEqual({
      range: "7d",
      model: "gpt-4.1",
      provider: "openai",
    });
    expect(modelsViewFromParams(new URLSearchParams("range=2y&provider=openai"))).toEqual({
      range: "24h",
      model: undefined,
      provider: undefined,
    });
  });

  it("writes only what differs from the default", () => {
    expect(modelsViewToParams({ range: "24h" }).toString()).toBe("");
    expect(modelsViewToParams({ range: "1h", model: "o4", provider: "openai" }).toString()).toBe("range=1h&model=o4&provider=openai");
  });

  it("finds the model a view asks for, by provider when one is given", () => {
    const series = (provider: string, model: string) => ({ provider, model, totals: stats(1), series: [] });
    const charted = [series("groq", "llama-4"), series("together", "llama-4")];
    expect(selectedModel(charted, { range: "24h", model: "llama-4" })?.provider).toBe("groq");
    expect(selectedModel(charted, { range: "24h", model: "llama-4", provider: "together" })?.provider).toBe("together");
    expect(selectedModel(charted, { range: "24h", model: "gpt-4.1" })).toBeUndefined();
    expect(selectedModel(charted, { range: "24h" })).toBeUndefined();
  });
});

describe("formatDurationTick", () => {
  it.each([
    [0, "0"],
    [250, "250 ms"],
    [2500, "2.5 s"],
    [30_000, "30 s"],
    [120_000, "2 min"],
  ])("%s -> %s", (ms, text) => expect(formatDurationTick(ms)).toBe(text));
});

describe("formatPercent", () => {
  it.each([
    [0, "0%"],
    [0.0004, "<0.1%"],
    [0.024, "2.4%"],
    [0.371, "37%"],
    [1, "100%"],
  ])("%s -> %s", (share, text) => expect(formatPercent(share)).toBe(text));
});

describe("niceTicks", () => {
  it.each([
    [0.37, [0, 0.1, 0.2, 0.3, 0.4]],
    [842, [0, 250, 500, 750, 1000]],
    [2400, [0, 1000, 2000, 3000]],
    [1, [0, 0.25, 0.5, 0.75, 1]],
    [0.0042, [0, 0.002, 0.004, 0.006]],
  ])("covers %s with round steps", (max, ticks) => expect(niceTicks(max)).toEqual(ticks));

  it("draws an empty axis when nothing was measured", () => {
    expect(niceTicks(0)).toEqual([0, 1]);
    expect(niceTicks(Number.NaN)).toEqual([0, 1]);
  });
});

describe("timeTicks", () => {
  const utc = () => 0;

  it("puts ticks on round hours", () => {
    const start = Date.UTC(2026, 11, 4, 10, 20);
    const { ticks, step } = timeTicks(start, start + 24 * HOUR, 6, utc);
    expect(step).toBe(6 * HOUR);
    expect(ticks.map((t) => new Date(t).toISOString().slice(11, 16))).toEqual(["12:00", "18:00", "00:00", "06:00"]);
  });

  it("follows the reader's time zone", () => {
    const start = Date.UTC(2026, 11, 4, 10, 20);
    const plusTwo = () => 2 * HOUR;
    const { ticks } = timeTicks(start, start + 24 * HOUR, 6, plusTwo);
    // 12:00, 18:00... in UTC+2 are 10:00, 16:00... in UTC.
    expect(ticks.map((t) => new Date(t).toISOString().slice(11, 16))).toEqual(["16:00", "22:00", "04:00", "10:00"]);
  });

  it("moves to days for long windows", () => {
    const start = Date.UTC(2026, 10, 4, 7);
    const { step } = timeTicks(start, start + 30 * 24 * HOUR, 6, utc);
    expect(step).toBe(7 * 24 * HOUR);
  });
});

describe("labels", () => {
  const at = Date.UTC(2026, 11, 4, 14, 0);

  it("shows the time of day under a day and the date from a day up", () => {
    expect(formatTick(at, HOUR, "en-GB", "UTC")).toBe("14:00");
    expect(formatTick(at, 24 * HOUR, "en-US", "UTC")).toBe("Dec 4");
  });

  it("names a bucket by its span", () => {
    expect(formatBucket(at, 15 * 60_000, "en-US", "UTC")).toMatch(/Dec 4.*14:00.*14:15/);
    expect(formatBucket(at, 24 * HOUR, "en-US", "UTC")).toBe("Dec 4");
  });
});
