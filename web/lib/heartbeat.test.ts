import { describe, expect, it } from "vitest";
import type { Trace } from "./api/types";
import {
  BEAT_MS,
  COLS_PER_BEAT,
  beatHeight,
  columnRun,
  groupBeats,
  hasTraffic,
  mixHex,
  readout,
  slowness,
  usualDuration,
} from "./heartbeat";

const T0 = Date.UTC(2026, 11, 5, 12, 0, 0);

function trace(id: string, offsetMs: number, extra: Partial<Trace> = {}): Trace {
  return {
    traceId: id,
    name: id,
    startedAt: new Date(T0 + offsetMs).toISOString(),
    endedAt: null,
    durationMs: null,
    status: "ok",
    userRef: null,
    sessionRef: null,
    tags: [],
    spanCount: 1,
    errorCount: 0,
    inputTokens: 0,
    outputTokens: 0,
    costUsd: 0,
    models: [],
    feedback: null,
    ...extra,
  };
}

describe("groupBeats", () => {
  it("puts traces in the beat their start falls in", () => {
    const beats = groupBeats([trace("a", 100), trace("b", 4_900), trace("c", 5_000)]);
    const slot = Math.floor(T0 / BEAT_MS);
    expect([...beats.keys()]).toEqual([slot, slot + 1]);
    expect(beats.get(slot)!.traces.map((t) => t.traceId).sort()).toEqual(["a", "b"]);
  });

  it("orders a beat's traces failures first, then slowest", () => {
    const beats = groupBeats([
      trace("fast", 0, { durationMs: 200 }),
      trace("unmeasured", 0),
      trace("slow", 0, { durationMs: 3_000 }),
      trace("failed", 0, { durationMs: 100, status: "error" }),
    ]);
    const beat = [...beats.values()][0]!;
    expect(beat.traces.map((t) => t.traceId)).toEqual(["failed", "slow", "fast", "unmeasured"]);
    expect(beat.errors).toBe(1);
    expect(beat.slowestMs).toBe(3_000);
  });

  it("skips traces without a readable start", () => {
    expect(groupBeats([trace("a", 0, { startedAt: "not a date" })]).size).toBe(0);
  });
});

describe("beatHeight", () => {
  it.each([
    [0, 0],
    [1, 0.5],
    [2, 2 / 3],
    [4, 5 / 6],
    [8, 1],
    [500, 1],
  ])("%s requests -> %s", (count, height) => expect(beatHeight(count)).toBeCloseTo(height));
});

describe("speed", () => {
  it("takes the median as the usual duration", () => {
    expect(usualDuration([trace("a", 0, { durationMs: 100 }), trace("b", 0, { durationMs: 300 }), trace("c", 0)])).toBe(200);
    expect(usualDuration([trace("a", 0)])).toBeNull();
  });

  it("calls a beat slow from 1.25 times the usual, fully at 2.5 times", () => {
    expect(slowness(1_000, 1_000)).toBe(0);
    expect(slowness(1_875, 1_000)).toBeCloseTo(0.5);
    expect(slowness(9_000, 1_000)).toBe(1);
    expect(slowness(null, 1_000)).toBe(0);
    expect(slowness(500, null)).toBe(0);
  });

  it("mixes colours", () => {
    expect(mixHex("#30d158", "#ff9f0a", 0)).toBe("#30d158");
    expect(mixHex("#30d158", "#ff9f0a", 1)).toBe("#ff9f0a");
    expect(mixHex("#000000", "#ffffff", 0.5)).toBe("#808080");
  });
});

describe("columnRun", () => {
  const strip = { rows: 13, baseline: 8 };

  it("stays on the baseline where there is no traffic", () => {
    expect(columnRun(1_000, new Map(), strip)).toEqual({ top: 8, bottom: 8, slot: null });
  });

  it("draws the spike as a vertical run that a busier beat makes taller", () => {
    const spikeOf = (count: number) => {
      const traces = Array.from({ length: count }, (_, i) => trace(`t${i}`, 0));
      const beats = groupBeats(traces);
      const slot = [...beats.keys()][0]!;
      const cols = Array.from({ length: COLS_PER_BEAT }, (_, i) => columnRun(slot * COLS_PER_BEAT + i, beats, strip));
      expect(cols.every((c) => c.slot === slot)).toBe(true);
      return Math.min(...cols.map((c) => c.top));
    };

    expect(spikeOf(1)).toBeGreaterThan(spikeOf(8));
    // Eight requests reach the top row.
    expect(spikeOf(8)).toBe(0);
  });

  it("dips below the baseline after the spike, inside the strip", () => {
    const beats = groupBeats(Array.from({ length: 8 }, (_, i) => trace(`t${i}`, 0)));
    const slot = [...beats.keys()][0]!;
    const lowest = Math.max(...Array.from({ length: COLS_PER_BEAT }, (_, i) => columnRun(slot * COLS_PER_BEAT + i, beats, strip).bottom));
    expect(lowest).toBeGreaterThan(8);
    expect(lowest).toBeLessThanOrEqual(12);
  });
});

describe("readout", () => {
  it("counts the window that ends at the given time", () => {
    const traces = [
      trace("old", -61_000, { durationMs: 900 }),
      trace("a", -30_000, { durationMs: 100 }),
      trace("b", -10_000, { durationMs: 300, status: "error" }),
      trace("later", 1_000),
    ];
    expect(readout(traces, T0)).toEqual({ count: 2, errors: 1, medianMs: 200 });
    expect(readout([], T0)).toEqual({ count: 0, errors: 0, medianMs: null });
  });

  it("tells whether anything started in a span", () => {
    const traces = [trace("a", -30_000)];
    expect(hasTraffic(traces, T0 - 40_000, T0)).toBe(true);
    expect(hasTraffic(traces, T0 - 20_000, T0)).toBe(false);
  });
});
