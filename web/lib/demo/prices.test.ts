import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { costAt, DEMO_PRICES, findPrice } from "./prices";
import { PRICES } from "./simulator";

interface SeedRow {
  provider: string;
  model: string;
  validFrom: string;
  inputPerMTok: number;
  outputPerMTok: number;
  cacheReadPerMTok?: number;
  cacheWritePerMTok?: number;
  cacheWriteLongPerMTok?: number;
}

const seed = JSON.parse(readFileSync(new URL("../../../src/Pulse.Data/Seed/model-prices.json", import.meta.url), "utf8")) as {
  asOf: string;
  prices: SeedRow[];
};

describe("the demo's price list", () => {
  it("is the seed's price of each model on the seed's date, ordered by provider and model", () => {
    const latest = new Map<string, SeedRow>();
    for (const row of seed.prices.filter((r) => r.validFrom <= seed.asOf)) {
      const key = `${row.provider}/${row.model}`;
      if ((latest.get(key)?.validFrom ?? "") <= row.validFrom) {
        latest.set(key, row);
      }
    }

    const expected = [...latest.values()]
      .sort((a, b) => (a.provider === b.provider ? (a.model < b.model ? -1 : 1) : a.provider < b.provider ? -1 : 1))
      .map((row) => ({
        provider: row.provider,
        model: row.model,
        inputPerMTok: row.inputPerMTok,
        outputPerMTok: row.outputPerMTok,
        cacheReadPerMTok: row.cacheReadPerMTok ?? null,
        cacheWritePerMTok: row.cacheWritePerMTok ?? null,
        cacheWriteLongPerMTok: row.cacheWriteLongPerMTok ?? null,
      }));
    expect(DEMO_PRICES).toEqual(expected);
  });

  it("prices every model the simulator calls", () => {
    for (const [model, price] of Object.entries(PRICES)) {
      expect(findPrice(price.provider, model)).toMatchObject({
        inputPerMTok: price.input,
        outputPerMTok: price.output,
        cacheReadPerMTok: price.cacheRead,
        cacheWritePerMTok: price.cacheWrite,
      });
    }
  });

  it("matches models like the API: any case, a models/ prefix or a date suffix", () => {
    expect(findPrice("OpenAI", "GPT-4.1")?.model).toBe("gpt-4.1");
    expect(findPrice("openai", "gpt-4.1-2025-04-14")?.model).toBe("gpt-4.1");
    expect(findPrice("google", "models/gemini-2.5-pro")?.model).toBe("gemini-2.5-pro");
    expect(findPrice("anthropic", "claude-haiku-4-5@20251001")?.model).toBe("claude-haiku-4-5");
    // A name that only looks like a known one is not priced.
    expect(findPrice("openai", "gpt-4.1-turbo")).toBeUndefined();
    expect(findPrice("google", "gpt-4.1")).toBeUndefined();
  });

  it("works out a cost to eight decimals", () => {
    const price = findPrice("openai", "gpt-4.1-mini")!;

    expect(costAt(price, 1_500, 400)).toBe(0.00124);
    expect(costAt(price, 1, 1)).toBe(0.000002);
    expect(costAt(findPrice("openai", "gpt-5-nano")!, 1, 0)).toBe(0.00000005);
    expect(costAt(price, 3_000_000_000, 0)).toBe(1_200);
  });

  it("prices cached input at the cache prices, or at the input price without them", () => {
    const sonnet = findPrice("anthropic", "claude-sonnet-4-6")!;
    // 1,000 plain at $3, 8,000 read at $0.30, 1,000 written at $3.75, 1,000 output at $15.
    expect(costAt(sonnet, 10_000, 1_000, 8_000, 1_000)).toBe(0.02415);
    // gpt-4.1 has a read price ($0.50) but no write price: writes cost the input price ($2).
    expect(costAt(findPrice("openai", "gpt-4.1")!, 10_000, 1_000, 8_000, 1_000)).toBe(0.016);
  });
});
