/**
 * The price list of the static demo: the seed prices the real API starts with
 * (src/Pulse.Data/Seed/model-prices.json), in the order `GET /v1/prices` lists
 * them. A test keeps the two the same.
 */
import type { ModelPrice } from "../api/types";

export const DEMO_PRICES: readonly ModelPrice[] = [
  { provider: "anthropic", model: "claude-fable-5", inputPerMTok: 10, outputPerMTok: 50, cacheReadPerMTok: 1, cacheWritePerMTok: 12.5, cacheWriteLongPerMTok: 20 },
  { provider: "anthropic", model: "claude-fable-5-1", inputPerMTok: 10, outputPerMTok: 50, cacheReadPerMTok: 0.25, cacheWritePerMTok: 12.5, cacheWriteLongPerMTok: 20 },
  { provider: "anthropic", model: "claude-fable-5-2", inputPerMTok: 8, outputPerMTok: 40, cacheReadPerMTok: 0.2, cacheWritePerMTok: 10, cacheWriteLongPerMTok: 16 },
  { provider: "anthropic", model: "claude-haiku-4-5", inputPerMTok: 1, outputPerMTok: 5, cacheReadPerMTok: 0.1, cacheWritePerMTok: 1.25, cacheWriteLongPerMTok: 2 },
  { provider: "anthropic", model: "claude-haiku-5-5", inputPerMTok: 0.1, outputPerMTok: 0.5, cacheReadPerMTok: 0.01, cacheWritePerMTok: 0.125, cacheWriteLongPerMTok: 0.2 },
  { provider: "anthropic", model: "claude-mythos-5", inputPerMTok: 10, outputPerMTok: 50, cacheReadPerMTok: 1, cacheWritePerMTok: 12.5, cacheWriteLongPerMTok: 20 },
  { provider: "anthropic", model: "claude-mythos-5-1", inputPerMTok: 10, outputPerMTok: 50, cacheReadPerMTok: 0.25, cacheWritePerMTok: 12.5, cacheWriteLongPerMTok: 20 },
  { provider: "anthropic", model: "claude-mythos-5-2", inputPerMTok: 8, outputPerMTok: 40, cacheReadPerMTok: 0.2, cacheWritePerMTok: 10, cacheWriteLongPerMTok: 16 },
  { provider: "anthropic", model: "claude-opus-4-6", inputPerMTok: 5, outputPerMTok: 25, cacheReadPerMTok: 0.5, cacheWritePerMTok: 6.25, cacheWriteLongPerMTok: 10 },
  { provider: "anthropic", model: "claude-opus-4-7", inputPerMTok: 5, outputPerMTok: 25, cacheReadPerMTok: 0.5, cacheWritePerMTok: 6.25, cacheWriteLongPerMTok: 10 },
  { provider: "anthropic", model: "claude-opus-4-8", inputPerMTok: 5, outputPerMTok: 25, cacheReadPerMTok: 0.5, cacheWritePerMTok: 6.25, cacheWriteLongPerMTok: 10 },
  { provider: "anthropic", model: "claude-opus-5", inputPerMTok: 5, outputPerMTok: 25, cacheReadPerMTok: 0.5, cacheWritePerMTok: 6.25, cacheWriteLongPerMTok: 10 },
  { provider: "anthropic", model: "claude-opus-5-5", inputPerMTok: 4, outputPerMTok: 20, cacheReadPerMTok: 0.2, cacheWritePerMTok: 5, cacheWriteLongPerMTok: 8 },
  { provider: "anthropic", model: "claude-sonnet-4-6", inputPerMTok: 3, outputPerMTok: 15, cacheReadPerMTok: 0.3, cacheWritePerMTok: 3.75, cacheWriteLongPerMTok: 6 },
  { provider: "anthropic", model: "claude-sonnet-5", inputPerMTok: 2, outputPerMTok: 10, cacheReadPerMTok: 0.2, cacheWritePerMTok: 2.5, cacheWriteLongPerMTok: 4 },
  { provider: "anthropic", model: "claude-sonnet-5-5", inputPerMTok: 2, outputPerMTok: 10, cacheReadPerMTok: 0.1, cacheWritePerMTok: 2.5, cacheWriteLongPerMTok: 4 },
  { provider: "google", model: "gemini-2.0-flash", inputPerMTok: 0.1, outputPerMTok: 0.4, cacheReadPerMTok: 0.025, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-2.5-flash", inputPerMTok: 0.3, outputPerMTok: 2.5, cacheReadPerMTok: 0.03, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-2.5-flash-lite", inputPerMTok: 0.1, outputPerMTok: 0.4, cacheReadPerMTok: 0.01, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-2.5-pro", inputPerMTok: 1.25, outputPerMTok: 10, cacheReadPerMTok: 0.125, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-3-flash-preview", inputPerMTok: 0.5, outputPerMTok: 3, cacheReadPerMTok: 0.05, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-3.1-flash-lite", inputPerMTok: 0.25, outputPerMTok: 1.5, cacheReadPerMTok: 0.025, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-3.1-pro-preview", inputPerMTok: 2, outputPerMTok: 12, cacheReadPerMTok: 0.2, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-3.5-flash-lite", inputPerMTok: 0.3, outputPerMTok: 2.5, cacheReadPerMTok: 0.03, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-3.6-flash", inputPerMTok: 0.75, outputPerMTok: 3.75, cacheReadPerMTok: 0.075, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-3.8-flash", inputPerMTok: 0.75, outputPerMTok: 3.75, cacheReadPerMTok: 0.075, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-4-argon", inputPerMTok: 4, outputPerMTok: 20, cacheReadPerMTok: 0.2, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-4-carbon", inputPerMTok: 4, outputPerMTok: 20, cacheReadPerMTok: 0.2, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-4-hydrogen", inputPerMTok: 1.5, outputPerMTok: 7.5, cacheReadPerMTok: 0.075, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "google", model: "gemini-4-neon", inputPerMTok: 3, outputPerMTok: 15, cacheReadPerMTok: 0.15, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-4.1", inputPerMTok: 2, outputPerMTok: 8, cacheReadPerMTok: 0.5, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-4.1-mini", inputPerMTok: 0.4, outputPerMTok: 1.6, cacheReadPerMTok: 0.1, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-4.1-nano", inputPerMTok: 0.1, outputPerMTok: 0.4, cacheReadPerMTok: null, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-4o", inputPerMTok: 2.5, outputPerMTok: 10, cacheReadPerMTok: 1.25, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-4o-mini", inputPerMTok: 0.15, outputPerMTok: 0.6, cacheReadPerMTok: 0.075, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5", inputPerMTok: 1.25, outputPerMTok: 10, cacheReadPerMTok: 0.125, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5-mini", inputPerMTok: 0.25, outputPerMTok: 2, cacheReadPerMTok: 0.025, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5-nano", inputPerMTok: 0.05, outputPerMTok: 0.4, cacheReadPerMTok: 0.005, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5-pro", inputPerMTok: 15, outputPerMTok: 120, cacheReadPerMTok: null, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.1", inputPerMTok: 1.25, outputPerMTok: 10, cacheReadPerMTok: 0.125, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.2", inputPerMTok: 1.75, outputPerMTok: 14, cacheReadPerMTok: 0.175, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.2-pro", inputPerMTok: 21, outputPerMTok: 168, cacheReadPerMTok: null, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.4", inputPerMTok: 2.5, outputPerMTok: 15, cacheReadPerMTok: 0.25, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.4-mini", inputPerMTok: 0.75, outputPerMTok: 4.5, cacheReadPerMTok: 0.075, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.4-nano", inputPerMTok: 0.2, outputPerMTok: 1.25, cacheReadPerMTok: 0.02, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.4-pro", inputPerMTok: 30, outputPerMTok: 180, cacheReadPerMTok: null, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.5", inputPerMTok: 5, outputPerMTok: 30, cacheReadPerMTok: 0.5, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.5-pro", inputPerMTok: 30, outputPerMTok: 180, cacheReadPerMTok: null, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "gpt-5.6-luna", inputPerMTok: 0.2, outputPerMTok: 1.2, cacheReadPerMTok: 0.02, cacheWritePerMTok: 0.25, cacheWriteLongPerMTok: 0.5 },
  { provider: "openai", model: "gpt-5.6-sol", inputPerMTok: 5, outputPerMTok: 30, cacheReadPerMTok: 0.5, cacheWritePerMTok: 6.25, cacheWriteLongPerMTok: 12.5 },
  { provider: "openai", model: "gpt-5.6-terra", inputPerMTok: 2, outputPerMTok: 12, cacheReadPerMTok: 0.2, cacheWritePerMTok: 2.5, cacheWriteLongPerMTok: 5 },
  { provider: "openai", model: "gpt-6-astra", inputPerMTok: 10, outputPerMTok: 50, cacheReadPerMTok: 1, cacheWritePerMTok: 12.5, cacheWriteLongPerMTok: 25 },
  { provider: "openai", model: "gpt-6-luna", inputPerMTok: 0.1, outputPerMTok: 0.5, cacheReadPerMTok: 0.01, cacheWritePerMTok: 0.125, cacheWriteLongPerMTok: 0.25 },
  { provider: "openai", model: "gpt-6-sol", inputPerMTok: 2, outputPerMTok: 10, cacheReadPerMTok: 0.2, cacheWritePerMTok: 2.5, cacheWriteLongPerMTok: 5 },
  { provider: "openai", model: "gpt-6.1-sol", inputPerMTok: 2, outputPerMTok: 10, cacheReadPerMTok: 0.1, cacheWritePerMTok: 2.5, cacheWriteLongPerMTok: 5 },
  { provider: "openai", model: "gpt-6.1-terra", inputPerMTok: 1, outputPerMTok: 5, cacheReadPerMTok: 0.05, cacheWritePerMTok: 1.25, cacheWriteLongPerMTok: 2.5 },
  { provider: "openai", model: "gpt-6.2-astra", inputPerMTok: 8, outputPerMTok: 40, cacheReadPerMTok: 0.4, cacheWritePerMTok: 10, cacheWriteLongPerMTok: 20 },
  { provider: "openai", model: "gpt-6.2-sol", inputPerMTok: 2, outputPerMTok: 10, cacheReadPerMTok: 0.1, cacheWritePerMTok: 2.5, cacheWriteLongPerMTok: 5 },
  { provider: "openai", model: "o3", inputPerMTok: 2, outputPerMTok: 8, cacheReadPerMTok: 0.5, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "o3-pro", inputPerMTok: 20, outputPerMTok: 80, cacheReadPerMTok: null, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
  { provider: "openai", model: "o4-mini", inputPerMTok: 1.1, outputPerMTok: 4.4, cacheReadPerMTok: null, cacheWritePerMTok: null, cacheWriteLongPerMTok: null },
];

/** `-2025-04-14`, `-20250929` or `@20250929` at the end of a model id. */
const DATE_SUFFIX = /(?:-\d{4}-\d{2}-\d{2}|[-@]\d{8})$/;

/** The price of a model, matched like the API does: any case, a `models/` prefix or a date suffix. */
export function findPrice(provider: string, model: string): ModelPrice | undefined {
  const p = provider.trim().toLowerCase();
  const exact = model.trim().toLowerCase();
  const bare = exact.startsWith("models/") ? exact.slice("models/".length) : exact;
  for (const candidate of new Set([exact, bare, bare.replace(DATE_SUFFIX, "")])) {
    const price = DEMO_PRICES.find((row) => row.provider === p && row.model === candidate);
    if (price !== undefined) {
      return price;
    }
  }

  return undefined;
}

/**
 * What tokens cost at a price, rounded to 8 decimals like the API. `read` and
 * `written` are the parts of the input read from and written to the prompt
 * cache, priced at the cache prices or, without them, at the input price
 * (docs/decisions/0042).
 */
export function costAt(price: ModelPrice, inputTokens: number, outputTokens: number, read = 0, written = 0): number {
  const input =
    (inputTokens - read - written) * price.inputPerMTok +
    read * (price.cacheReadPerMTok ?? price.inputPerMTok) +
    written * (price.cacheWritePerMTok ?? price.inputPerMTok);
  return Math.round(((input + outputTokens * price.outputPerMTok) / 1_000_000) * 1e8) / 1e8;
}
