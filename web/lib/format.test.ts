import { describe, expect, it } from "vitest";
import { ecg, ecgDots } from "./ecg";
import {
  formatAgo,
  formatCost,
  formatCount,
  formatDate,
  formatDateTime,
  formatTime,
  formatDuration,
  formatWhole,
  plural,
  shortId,
} from "./format";
import { MODEL_PALETTE, modelColor } from "./modelColor";

describe("formatCost", () => {
  it.each([
    [0, "$0"],
    [0.00001, "<$0.0001"],
    [0.0042, "$0.0042"],
    [0.124, "$0.124"],
    [0.5, "$0.50"],
    [12.5, "$12.50"],
    [1234.4, "$1,234"],
  ])("formats %d as %s", (usd, text) => expect(formatCost(usd)).toBe(text));
});

describe("formatDuration", () => {
  it.each([
    [0, "0 ms"],
    [0.42, "0.4 ms"],
    [842.4, "842 ms"],
    [999.7, "1.00 s"],
    [1840, "1.84 s"],
    [12_340, "12.3 s"],
    [125_000, "2m 05s"],
    [3_720_000, "1h 02m"],
  ])("formats %d ms as %s", (ms, text) => expect(formatDuration(ms)).toBe(text));
});

describe("formatCount", () => {
  it.each([
    [842, "842"],
    [12_480, "12,480"],
    [184_000, "184k"],
    [1_234_567, "1.23M"],
  ])("formats %d as %s", (value, text) => expect(formatCount(value)).toBe(text));

  it("has a variant that never shortens", () => {
    expect(formatWhole(1_234_567)).toBe("1,234,567");
    expect(formatWhole(842)).toBe("842");
  });
});

describe("formatAgo", () => {
  const now = Date.parse("2026-12-02T12:00:00Z");

  it.each([
    ["2026-12-02T11:59:58Z", "just now"],
    ["2026-12-02T11:59:15Z", "45 s ago"],
    ["2026-12-02T11:48:00Z", "12 min ago"],
    ["2026-12-02T09:00:00Z", "3 h ago"],
    ["2026-11-26T12:00:00Z", "6 d ago"],
    ["2026-11-02T12:00:00Z", "2 Nov 2026"],
  ])("formats %s", (iso, text) => expect(formatAgo(iso, now, "en-GB")).toBe(text));
});

describe("dates", () => {
  it("formats in the given zone", () => {
    expect(formatDate("2026-12-02T23:30:00Z", "en-GB", "UTC")).toBe("2 Dec 2026");
    expect(formatDateTime("2026-12-02T12:00:05Z", "en-GB", "UTC")).toBe("2 Dec 2026, 12:00:05");
    expect(formatTime("2026-12-02T00:00:05Z", "en-GB", "UTC")).toBe("00:00:05");
  });
});

describe("small helpers", () => {
  it("shortens ids and counts", () => {
    expect(shortId("4bf92f3577b34da6a3ce929d0e0e4736")).toBe("4bf92f35");
    expect(plural(1, "key")).toBe("1 key");
    expect(plural(3, "key")).toBe("3 keys");
  });
});

describe("modelColor", () => {
  it("gives a model the same palette colour every time, whatever its case", () => {
    expect(modelColor("gpt-4.1")).toBe(modelColor("gpt-4.1"));
    expect(modelColor("GPT-4.1 ")).toBe(modelColor("gpt-4.1"));
    expect(MODEL_PALETTE).toContain(modelColor("claude-opus-5-5"));
  });

  it("spreads models over the palette", () => {
    const models = ["gpt-4.1", "gpt-4.1-mini", "o4", "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "gemini-3-pro", "llama-4"];
    expect(new Set(models.map(modelColor)).size).toBeGreaterThanOrEqual(4);
  });
});

describe("ecg", () => {
  it("peaks at the R wave and is flat between beats", () => {
    expect(ecg(0.335)).toBeCloseTo(1, 1);
    expect(Math.abs(ecg(0.9))).toBeLessThan(0.01);
    expect(ecg(1.335)).toBeCloseTo(ecg(0.335), 10);
  });

  it("dips below the line around the spike", () => {
    expect(ecg(0.37)).toBeLessThan(0);
  });
});

describe("ecgDots", () => {
  const options = { cols: 60, rows: 12, beats: 2 };

  it("lights at least one dot in every column, inside the grid", () => {
    const dots = ecgDots(options);
    expect(new Set(dots.map((d) => d.col)).size).toBe(60);
    for (const dot of dots) {
      expect(dot.row).toBeGreaterThanOrEqual(0);
      expect(dot.row).toBeLessThan(12);
    }
  });

  it("draws the spike as a solid run up to the top row", () => {
    const dots = ecgDots(options);
    const tallest = Math.max(...Array.from({ length: 60 }, (_, col) => dots.filter((d) => d.col === col).length));
    expect(tallest).toBeGreaterThan(5);
    expect(dots.some((d) => d.row === 0)).toBe(true);
  });

  it("is a flat line with no amplitude", () => {
    const dots = ecgDots({ ...options, amplitude: 0 });
    expect(dots).toHaveLength(60);
    expect(new Set(dots.map((d) => d.row))).toEqual(new Set([7]));
  });
});
