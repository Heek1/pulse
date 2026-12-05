/**
 * The price list of the static demo: the seed prices the real API starts with
 * (src/Pulse.Data/Seed/model-prices.json), in the order `GET /v1/prices` lists
 * them. A test keeps the two the same.
 */
import type { ModelPrice } from "../api/types";

export const DEMO_PRICES: readonly ModelPrice[] = [
  { provider: "anthropic", model: "claude-fable-5", inputPerMTok: 10, outputPerMTok: 50 },
  { provider: "anthropic", model: "claude-fable-5-1", inputPerMTok: 10, outputPerMTok: 50 },
  { provider: "anthropic", model: "claude-fable-5-2", inputPerMTok: 8, outputPerMTok: 40 },
  { provider: "anthropic", model: "claude-haiku-4-5", inputPerMTok: 1, outputPerMTok: 5 },
  { provider: "anthropic", model: "claude-haiku-5-5", inputPerMTok: 0.1, outputPerMTok: 0.5 },
  { provider: "anthropic", model: "claude-opus-4-6", inputPerMTok: 5, outputPerMTok: 25 },
  { provider: "anthropic", model: "claude-opus-4-7", inputPerMTok: 5, outputPerMTok: 25 },
  { provider: "anthropic", model: "claude-opus-4-8", inputPerMTok: 5, outputPerMTok: 25 },
  { provider: "anthropic", model: "claude-opus-5", inputPerMTok: 5, outputPerMTok: 25 },
  { provider: "anthropic", model: "claude-opus-5-5", inputPerMTok: 4, outputPerMTok: 20 },
  { provider: "anthropic", model: "claude-sonnet-4-6", inputPerMTok: 3, outputPerMTok: 15 },
  { provider: "anthropic", model: "claude-sonnet-5", inputPerMTok: 2, outputPerMTok: 10 },
  { provider: "anthropic", model: "claude-sonnet-5-5", inputPerMTok: 2, outputPerMTok: 10 },
  { provider: "google", model: "gemini-2.0-flash", inputPerMTok: 0.1, outputPerMTok: 0.4 },
  { provider: "google", model: "gemini-2.5-flash", inputPerMTok: 0.3, outputPerMTok: 2.5 },
  { provider: "google", model: "gemini-2.5-flash-lite", inputPerMTok: 0.1, outputPerMTok: 0.4 },
  { provider: "google", model: "gemini-2.5-pro", inputPerMTok: 1.25, outputPerMTok: 10 },
  { provider: "openai", model: "gpt-4.1", inputPerMTok: 2, outputPerMTok: 8 },
  { provider: "openai", model: "gpt-4.1-mini", inputPerMTok: 0.4, outputPerMTok: 1.6 },
  { provider: "openai", model: "gpt-4.1-nano", inputPerMTok: 0.1, outputPerMTok: 0.4 },
  { provider: "openai", model: "gpt-4o", inputPerMTok: 2.5, outputPerMTok: 10 },
  { provider: "openai", model: "gpt-4o-mini", inputPerMTok: 0.15, outputPerMTok: 0.6 },
  { provider: "openai", model: "gpt-5", inputPerMTok: 1.25, outputPerMTok: 10 },
  { provider: "openai", model: "gpt-5-mini", inputPerMTok: 0.25, outputPerMTok: 2 },
  { provider: "openai", model: "gpt-5-nano", inputPerMTok: 0.05, outputPerMTok: 0.4 },
  { provider: "openai", model: "o3", inputPerMTok: 2, outputPerMTok: 8 },
  { provider: "openai", model: "o4-mini", inputPerMTok: 1.1, outputPerMTok: 4.4 },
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

/** What tokens cost at a price, rounded to 8 decimals like the API. */
export function costAt(price: ModelPrice, inputTokens: number, outputTokens: number): number {
  return Math.round(((inputTokens * price.inputPerMTok + outputTokens * price.outputPerMTok) / 1_000_000) * 1e8) / 1e8;
}
