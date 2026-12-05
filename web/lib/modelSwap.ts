/**
 * The Model Swap page's state in the address, and how it shows a difference
 * in cost. The simulation itself runs in the API (docs/decisions/0022).
 */
import type { ModelPrice, SwapDay, SwapTotals } from "./api/types";
import { formatCost } from "./format";
import type { TraceRange } from "./traceFilters";

/** Windows the page offers; a simulation covers at most 31 days. */
export const SWAP_RANGES = ["24h", "7d", "30d"] as const satisfies readonly TraceRange[];
export type SwapRange = (typeof SWAP_RANGES)[number];
export const DEFAULT_SWAP_RANGE: SwapRange = "30d";

export interface ModelRef {
  provider: string;
  model: string;
}

export interface SwapView {
  range: SwapRange;
  /** The model to price the calls at; the page picks one when it is not given. */
  target?: ModelRef;
  /** Swap only this model's calls; every model call without it. */
  source?: ModelRef;
}

/** The model the page shows until another is chosen. */
export const DEFAULT_TARGET: ModelRef = { provider: "openai", model: "gpt-5-mini" };

const MAX_TEXT = 200;

/** "openai/gpt-4.1-mini": the provider holds no slash; the model may. */
export function parseModelRef(value: string | null): ModelRef | undefined {
  const text = value?.trim().slice(0, MAX_TEXT) ?? "";
  const slash = text.indexOf("/");
  if (slash <= 0 || slash === text.length - 1) {
    return undefined;
  }

  return { provider: text.slice(0, slash).toLowerCase(), model: text.slice(slash + 1) };
}

export function formatModelRef(ref: ModelRef): string {
  return `${ref.provider}/${ref.model}`;
}

export function sameModel(a: ModelRef | undefined | null, b: ModelRef | undefined | null): boolean {
  if (!a || !b) {
    return false;
  }

  return a.provider.toLowerCase() === b.provider.toLowerCase() && a.model.toLowerCase() === b.model.toLowerCase();
}

export function swapViewFromParams(params: Pick<URLSearchParams, "get">): SwapView {
  const range = SWAP_RANGES.find((r) => r === params.get("range")) ?? DEFAULT_SWAP_RANGE;
  return { range, target: parseModelRef(params.get("target")), source: parseModelRef(params.get("source")) };
}

/** The query string of a view, without defaults, so links stay short. */
export function swapViewToParams(view: SwapView): URLSearchParams {
  const params = new URLSearchParams();
  if (view.range !== DEFAULT_SWAP_RANGE) {
    params.set("range", view.range);
  }

  if (view.source) {
    params.set("source", formatModelRef(view.source));
  }

  if (view.target) {
    params.set("target", formatModelRef(view.target));
  }

  return params;
}

/**
 * The priced model the page simulates: the one asked for, else the default,
 * else the first in the list. `unknown` is true when the one asked for has no price.
 */
export function pickTarget(prices: readonly ModelPrice[], wanted?: ModelRef): { price: ModelPrice | undefined; unknown: boolean } {
  const asked = wanted ? prices.find((p) => sameModel(p, wanted)) : undefined;
  if (asked) {
    return { price: asked, unknown: false };
  }

  return { price: prices.find((p) => sameModel(p, DEFAULT_TARGET)) ?? prices[0], unknown: wanted !== undefined };
}

/** What the swap changes: simulated minus recorded, and that as a share of what was recorded. */
export function difference(totals: Pick<SwapTotals, "recordedCostUsd" | "simulatedCostUsd">): { usd: number; share: number | null } {
  const usd = totals.simulatedCostUsd - totals.recordedCostUsd;
  return { usd, share: totals.recordedCostUsd > 0 ? usd / totals.recordedCostUsd : null };
}

const MINUS = "−";

/** "−$12.40" when cheaper, "+$3.10" when dearer, "$0" when the same. */
export function formatDifference(usd: number, locale?: string): string {
  // Below a hundredth of a cent the difference is rounding, not a change.
  if (Math.abs(usd) < 0.00005) {
    return "$0";
  }

  return `${usd < 0 ? MINUS : "+"}${formatCost(Math.abs(usd), locale)}`;
}

/** A price per million tokens: "$0.40", "$2.50", "$0.075". */
export function formatPrice(usd: number, locale?: string): string {
  return `$${new Intl.NumberFormat(locale ?? "en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 }).format(usd)}`;
}

/** "−73.9%", "+21%", "0%". */
export function formatShare(share: number, locale?: string): string {
  const percent = Math.abs(share) * 100;
  if (percent < 0.05) {
    return "0%";
  }

  const text = new Intl.NumberFormat(locale ?? "en-US", { maximumFractionDigits: percent < 10 ? 1 : 0 }).format(percent);
  return `${share < 0 ? MINUS : "+"}${text}%`;
}

const DAY_MS = 86_400_000;

export interface DayPoint {
  /** Local midnight of the day's date, so charts label it with that date. */
  at: number;
  day: SwapDay | undefined;
}

/** Every UTC day of the window, oldest first, with its calls if it had any. */
export function dayGrid(from: string, to: string, days: readonly SwapDay[]): DayPoint[] {
  const byDay = new Map(days.map((d) => [d.day, d]));
  const first = Math.floor(Date.parse(from) / DAY_MS);
  const last = Math.ceil(Date.parse(to) / DAY_MS);
  const grid: DayPoint[] = [];
  for (let day = first; day < last; day++) {
    const date = new Date(day * DAY_MS);
    grid.push({
      at: new Date(date.getUTCFullYear(), date.getUTCMonth(), date.getUTCDate()).getTime(),
      day: byDay.get(date.toISOString().slice(0, 10)),
    });
  }

  return grid;
}
