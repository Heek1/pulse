import { describe, expect, it } from "vitest";
import type { ModelPrice } from "./api/types";
import {
  dayGrid,
  difference,
  formatDifference,
  formatPrice,
  formatShare,
  parseModelRef,
  pickTarget,
  swapViewFromParams,
  swapViewToParams,
} from "./modelSwap";

const PRICES: ModelPrice[] = [
  { provider: "anthropic", model: "claude-haiku-5-5", inputPerMTok: 0.1, outputPerMTok: 0.5 },
  { provider: "openai", model: "gpt-4.1", inputPerMTok: 2, outputPerMTok: 8 },
  { provider: "openai", model: "gpt-5-mini", inputPerMTok: 0.25, outputPerMTok: 2 },
];

describe("the swap view in the address", () => {
  it("reads the window, the target and the source", () => {
    const view = swapViewFromParams(new URLSearchParams("range=7d&target=OpenAI/gpt-4.1&source=google/models/gemini-2.5-pro"));

    expect(view).toEqual({
      range: "7d",
      target: { provider: "openai", model: "gpt-4.1" },
      source: { provider: "google", model: "models/gemini-2.5-pro" },
    });
  });

  it("falls back to 30 days and ignores what it cannot read", () => {
    expect(swapViewFromParams(new URLSearchParams("range=1h&target=gpt-4.1&source=/x"))).toEqual({
      range: "30d",
      target: undefined,
      source: undefined,
    });
    expect(parseModelRef("openai/")).toBeUndefined();
  });

  it("writes only what is not the default", () => {
    expect(swapViewToParams({ range: "30d" }).toString()).toBe("");
    expect(
      swapViewToParams({ range: "24h", source: { provider: "openai", model: "gpt-4.1" }, target: { provider: "openai", model: "gpt-4.1-mini" } }).toString(),
    ).toBe("range=24h&source=openai%2Fgpt-4.1&target=openai%2Fgpt-4.1-mini");
  });
});

describe("the target", () => {
  it("is the model asked for, matched in any case", () => {
    expect(pickTarget(PRICES, { provider: "OpenAI", model: "GPT-4.1" })).toEqual({ price: PRICES[1], unknown: false });
  });

  it("is the default when none is asked for, and says so when the one asked for has no price", () => {
    expect(pickTarget(PRICES)).toEqual({ price: PRICES[2], unknown: false });
    expect(pickTarget(PRICES, { provider: "openai", model: "gpt-9" })).toEqual({ price: PRICES[2], unknown: true });
    expect(pickTarget(PRICES.slice(0, 2)).price).toBe(PRICES[0]);
    expect(pickTarget([]).price).toBeUndefined();
  });
});

describe("a difference in cost", () => {
  it("is what the swap adds, and its share of what was recorded", () => {
    expect(difference({ recordedCostUsd: 200, simulatedCostUsd: 50 })).toEqual({ usd: -150, share: -0.75 });
    expect(difference({ recordedCostUsd: 0, simulatedCostUsd: 0 })).toEqual({ usd: 0, share: null });
  });

  it("reads with its sign", () => {
    expect(formatDifference(-2891.29)).toBe("−$2,891");
    expect(formatDifference(3.1)).toBe("+$3.10");
    expect(formatDifference(0.00001)).toBe("$0");
    expect(formatShare(-0.739)).toBe("−74%");
    expect(formatShare(0.0213)).toBe("+2.1%");
    expect(formatShare(0.0001)).toBe("0%");
    expect(formatPrice(0.4)).toBe("$0.40");
    expect(formatPrice(0.075)).toBe("$0.075");
    expect(formatPrice(10)).toBe("$10.00");
  });
});

describe("the day grid", () => {
  it("has every UTC day of the window, with or without calls", () => {
    const day = { calls: 1, inputTokens: 10, outputTokens: 5, recordedCostUsd: 0.1, simulatedCostUsd: 0.05 };
    const grid = dayGrid("2026-11-30T15:30:00Z", "2026-12-02T15:30:00Z", [
      { day: "2026-11-30", ...day },
      { day: "2026-12-02", ...day },
    ]);

    expect(grid.map((point) => new Date(point.at).getDate())).toEqual([30, 1, 2]);
    expect(grid.map((point) => point.day?.day ?? null)).toEqual(["2026-11-30", null, "2026-12-02"]);
  });
});
