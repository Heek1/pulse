/**
 * The Model Swap Simulator of the static demo: the same rules as the API's
 * (src/Pulse.Core/Simulation/ModelSwap.cs, docs/decisions/0022). The recorded
 * token counts of model calls are priced again at the target model's price;
 * only calls with a recorded cost are compared. Input read from or written to
 * the prompt cache is priced at the target's cache prices, as if it hit the
 * cache as often (docs/decisions/0042).
 */
import type { LatencyEstimate, ModelPrice, ModelSwap, SwapCacheTokens, SwapModel, SwapTotals } from "../api/types";
import { costAt } from "./prices";

/** Features and users listed: the costliest. */
export const MAX_GROUPS = 10;

/** One group's priced calls (a day, a feature or a user) on one source model. */
export interface SwapUsage {
  key: string | null;
  provider: string;
  model: string;
  calls: number;
  inputTokens: number;
  outputTokens: number;
  /** The parts of `inputTokens` read from and written to the prompt cache. */
  cacheReadTokens: number;
  cacheWriteTokens: number;
  costUsd: number;
}

export interface SwapInput {
  from: string;
  to: string;
  target: ModelPrice;
  source: { provider: string; model: string } | null;
  /** Usage per UTC day (yyyy-mm-dd), per feature and per user, of the calls being swapped. */
  days: readonly SwapUsage[];
  features: readonly SwapUsage[];
  users: readonly SwapUsage[];
  latency: { recorded: LatencyEstimate; target: LatencyEstimate };
}

const round8 = (value: number) => Math.round(value * 1e8) / 1e8;

function cached(target: ModelPrice, usage: readonly SwapUsage[]): SwapTotals & Required<SwapCacheTokens> {
  let calls = 0;
  let inputTokens = 0;
  let outputTokens = 0;
  let cacheReadTokens = 0;
  let cacheWriteTokens = 0;
  let recorded = 0;
  for (const u of usage) {
    calls += u.calls;
    inputTokens += u.inputTokens;
    outputTokens += u.outputTokens;
    cacheReadTokens += u.cacheReadTokens;
    cacheWriteTokens += u.cacheWriteTokens;
    recorded += u.costUsd;
  }

  return {
    calls,
    inputTokens,
    outputTokens,
    cacheReadTokens,
    cacheWriteTokens,
    recordedCostUsd: round8(recorded),
    simulatedCostUsd: costAt(target, inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens),
  };
}

/** A day's, feature's or user's line, which, as in the API, does not list the cached tokens. */
function line(target: ModelPrice, usage: readonly SwapUsage[]): SwapTotals {
  const { calls, inputTokens, outputTokens, recordedCostUsd, simulatedCostUsd } = cached(target, usage);
  return { calls, inputTokens, outputTokens, recordedCostUsd, simulatedCostUsd };
}

function groups(usage: readonly SwapUsage[], keyOf: (u: SwapUsage) => string | null): Map<string | null, SwapUsage[]> {
  const grouped = new Map<string | null, SwapUsage[]>();
  for (const u of usage) {
    const key = keyOf(u);
    const list = grouped.get(key);
    if (list === undefined) {
      grouped.set(key, [u]);
    } else {
      list.push(u);
    }
  }

  return grouped;
}

/** Ordinal order with null first, like the API's. */
function ordinal(a: string | null, b: string | null): number {
  if (a === b) {
    return 0;
  }

  if (a === null || b === null) {
    return a === null ? -1 : 1;
  }

  return a < b ? -1 : 1;
}

function lines(target: ModelPrice, usage: readonly SwapUsage[]): (SwapTotals & { key: string | null })[] {
  return [...groups(usage, (u) => u.key)].map(([key, rows]) => ({ key, ...line(target, rows) }));
}

function costliest<T extends SwapTotals & { key: string | null }>(rows: T[]): T[] {
  return rows
    .filter((row) => row.calls > 0)
    .sort((a, b) => b.recordedCostUsd - a.recordedCostUsd || ordinal(a.key, b.key))
    .slice(0, MAX_GROUPS);
}

export function simulateSwap(input: SwapInput): ModelSwap {
  const { target } = input;
  const models: SwapModel[] = [...groups(input.days, (u) => `${u.provider}\u0000${u.model}`).values()]
    .map((rows) => ({ provider: rows[0]!.provider, model: rows[0]!.model, ...cached(target, rows), unpricedCalls: 0 }))
    .sort(
      (a, b) => b.recordedCostUsd - a.recordedCostUsd || ordinal(a.provider, b.provider) || ordinal(a.model, b.model),
    );

  return {
    from: input.from,
    to: input.to,
    target,
    source: input.source,
    totals: cached(target, input.days),
    unpricedCalls: 0,
    latency: input.latency,
    days: lines(target, input.days)
      .sort((a, b) => ordinal(a.key, b.key))
      .map(({ key, ...totals }) => ({ day: key ?? "", ...totals })),
    features: costliest(lines(target, input.features)).map(({ key, ...totals }) => ({ name: key, ...totals })),
    users: costliest(lines(target, input.users).filter((row) => row.key !== null)).map(({ key, ...totals }) => ({
      userRef: key!,
      ...totals,
    })),
    models,
  };
}
