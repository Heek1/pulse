/**
 * Shapes model metrics for the charts: a full grid of time buckets (the API
 * leaves out buckets without calls), clean axis ticks and readable labels.
 */
import type { CallStats, MetricsInterval, MetricsPoint, ModelMetrics, ModelSeries } from "./api/types";
import { DEFAULT_RANGE, RANGES, type TraceRange } from "./traceFilters";

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;

export const INTERVAL_MS: Record<MetricsInterval, number> = {
  "1m": MINUTE,
  "5m": 5 * MINUTE,
  "15m": 15 * MINUTE,
  "1h": HOUR,
  "6h": 6 * HOUR,
  "1d": DAY,
};

/** "per minute", "per 15 minutes", "per hour", "per day". */
export const INTERVAL_LABEL: Record<MetricsInterval, string> = {
  "1m": "minute",
  "5m": "5 minutes",
  "15m": "15 minutes",
  "1h": "hour",
  "6h": "6 hours",
  "1d": "day",
};

/** The API counts buckets in whole steps from this instant (2000-01-01 UTC). */
const ORIGIN = Date.UTC(2000, 0, 1);

/** Never draw more buckets than this, whatever the API returns. */
const MAX_BUCKETS = 1_000;

export interface Bucket {
  /** Start of the bucket, in epoch milliseconds. */
  at: number;
  /** Null when no model call fell in the bucket. */
  stats: CallStats | null;
}

/** Every bucket of the window in order, including the empty ones. */
export function bucketGrid(from: string, to: string, interval: MetricsInterval, points: readonly MetricsPoint[]): Bucket[] {
  const byStart = new Map(points.map((point) => [Date.parse(point.at), point.stats]));
  return bucketStarts(from, to, interval).map((at) => ({ at, stats: byStart.get(at) ?? null }));
}

/** The start of every bucket of a window, aligned as the API aligns them, in epoch milliseconds. */
export function bucketStarts(from: string, to: string, interval: MetricsInterval): number[] {
  const step = INTERVAL_MS[interval];
  const start = ORIGIN + Math.floor((Date.parse(from) - ORIGIN) / step) * step;
  const end = Date.parse(to);
  const starts: number[] = [];
  for (let at = start; at < end && starts.length < MAX_BUCKETS; at += step) {
    starts.push(at);
  }

  return starts;
}

/** What the Models page shows; kept in the URL so a view can be shared. */
export interface ModelsView {
  range: TraceRange;
  /** Chart one model instead of all of them. */
  model?: string;
  /** The model's provider, when two providers serve a model of the same name. */
  provider?: string;
}

const MAX_PARAM = 200;

function param(params: URLSearchParams, name: string): string | undefined {
  const value = params.get(name)?.trim();
  return value ? value.slice(0, MAX_PARAM) : undefined;
}

export function modelsViewFromParams(params: URLSearchParams): ModelsView {
  const range = RANGES.find((r) => r.value === params.get("range"))?.value ?? DEFAULT_RANGE;
  const model = param(params, "model");
  return { range, model, provider: model ? param(params, "provider") : undefined };
}

/** The query string of a view, leaving out what is the default. */
export function modelsViewToParams(view: ModelsView): URLSearchParams {
  const params = new URLSearchParams();
  if (view.range !== DEFAULT_RANGE) {
    params.set("range", view.range);
  }

  if (view.model) {
    params.set("model", view.model);
    if (view.provider) {
      params.set("provider", view.provider);
    }
  }

  return params;
}

/** The charted model a view asks for, if the data has it. */
export function selectedModel(charted: readonly ModelSeries[], view: ModelsView): ModelSeries | undefined {
  if (!view.model) {
    return undefined;
  }

  return charted.find((m) => m.model === view.model && (view.provider === undefined || m.provider === view.provider));
}

/** Models that come with a time series: the API charts only the costliest few. */
export function chartedModels(metrics: ModelMetrics): ModelSeries[] {
  return metrics.models.filter((model) => model.series.length > 0);
}

/** The share of calls that failed, from 0 to 1. */
export function errorRate(stats: CallStats): number {
  return stats.calls > 0 ? stats.errors / stats.calls : 0;
}

/** Duration ticks in one short style: "0", "250 ms", "2.5 s", "30 s", "2 min". */
export function formatDurationTick(ms: number): string {
  if (ms <= 0) {
    return "0";
  }

  if (ms < 1_000) {
    return `${Number(ms.toPrecision(3))} ms`;
  }

  return ms < MINUTE ? `${Number((ms / 1_000).toFixed(2))} s` : `${Number((ms / MINUTE).toFixed(2))} min`;
}

/** "0%", "<0.1%", "2.4%", "37%". */
export function formatPercent(share: number): string {
  if (share <= 0) {
    return "0%";
  }

  if (share < 0.001) {
    return "<0.1%";
  }

  return share < 0.1 ? `${(share * 100).toFixed(1)}%` : `${Math.round(share * 100)}%`;
}

/**
 * Value-axis ticks from zero to a round number at or above max: steps of 1, 2,
 * 2.5 or 5 times a power of ten, about `count` of them.
 */
export function niceTicks(max: number, count = 4): number[] {
  if (!(max > 0) || !Number.isFinite(max)) {
    return [0, 1];
  }

  const rough = max / count;
  const power = 10 ** Math.floor(Math.log10(rough));
  const step = [1, 2, 2.5, 5, 10].map((m) => m * power).find((s) => s >= rough) ?? 10 * power;
  const ticks: number[] = [];
  for (let i = 0; i * step < max + step / 2 && ticks.length <= count + 1; i++) {
    // Rounding keeps 0.1 + 0.2 from showing up as 0.30000000000000004.
    ticks.push(Number((i * step).toPrecision(12)));
  }

  if (ticks[ticks.length - 1]! < max) {
    ticks.push(Number((ticks.length * step).toPrecision(12)));
  }

  return ticks;
}

const TICK_STEPS = [
  5 * MINUTE,
  10 * MINUTE,
  15 * MINUTE,
  30 * MINUTE,
  HOUR,
  2 * HOUR,
  3 * HOUR,
  6 * HOUR,
  12 * HOUR,
  DAY,
  2 * DAY,
  7 * DAY,
];

/** The reader's offset from UTC at an instant, in milliseconds. */
export function localOffset(at: number): number {
  return -new Date(at).getTimezoneOffset() * MINUTE;
}

/**
 * Time-axis ticks on round local times (every 3 hours, every day...), at most
 * `maxTicks` of them between start and end.
 */
export function timeTicks(start: number, end: number, maxTicks: number, offset: (at: number) => number = localOffset): { ticks: number[]; step: number } {
  const span = Math.max(0, end - start);
  const step = TICK_STEPS.find((s) => span / s <= Math.max(1, maxTicks)) ?? TICK_STEPS[TICK_STEPS.length - 1]!;
  const shift = offset(start);
  const ticks: number[] = [];
  for (let at = Math.ceil((start + shift) / step) * step - shift; at <= end; at += step) {
    ticks.push(at);
  }

  return { ticks, step };
}

/** A tick label: "14:00" under a day, "Dec 4" from a day up. */
export function formatTick(at: number, step: number, locale?: string, timeZone?: string): string {
  const options: Intl.DateTimeFormatOptions =
    step < DAY ? { hour: "2-digit", minute: "2-digit", hourCycle: "h23" } : { month: "short", day: "numeric" };
  return new Intl.DateTimeFormat(locale, { ...options, timeZone }).format(at);
}

/** A bucket's span: "Dec 4, 14:00 – 14:15" under a day, "Dec 4" for a day. */
export function formatBucket(at: number, step: number, locale?: string, timeZone?: string): string {
  if (step >= DAY) {
    return new Intl.DateTimeFormat(locale, { month: "short", day: "numeric", timeZone }).format(at);
  }

  const format = new Intl.DateTimeFormat(locale, {
    month: "short",
    day: "numeric",
    hour: "2-digit",
    minute: "2-digit",
    hourCycle: "h23",
    timeZone,
  });
  return format.formatRange(at, at + step);
}
