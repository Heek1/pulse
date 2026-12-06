import type { MetricsInterval, MetricsQuery, PrivacyMetrics } from "@/lib/api/types";
import { bucketStarts, INTERVAL_MS } from "@/lib/metrics";

const HOUR = 3_600_000;
const DAY = 24 * HOUR;

/** The windows the Privacy Shield page offers, each with a step that keeps the matrix around 30 columns. */
export const PRIVACY_RANGES = [
  { value: "24h", label: "24 hours", ms: DAY, interval: "1h" },
  { value: "7d", label: "7 days", ms: 7 * DAY, interval: "6h" },
  { value: "30d", label: "30 days", ms: 30 * DAY, interval: "1d" },
] as const satisfies readonly { value: string; label: string; ms: number; interval: MetricsInterval }[];

export type PrivacyRange = (typeof PRIVACY_RANGES)[number]["value"];

export const DEFAULT_PRIVACY_RANGE: PrivacyRange = "7d";

/** Strings the SDK dropped because the app's own redact hook raised: privacy failed closed. */
export const REDACT_FAILED = "redact_failed";

/** The most kinds the API breaks out per bucket; the rest are only in each bucket's total. */
export const SERIES_KINDS = 8;

const BUILT_IN: Record<string, string> = {
  email: "Email addresses",
  phone: "Phone numbers",
  card: "Card numbers",
  iban: "IBANs",
  secret: "API keys and secrets",
  jwt: "JSON Web Tokens",
  [REDACT_FAILED]: "Dropped by the redact hook",
};

export function privacyRangeFromParams(params: URLSearchParams): PrivacyRange {
  const range = params.get("range");
  return PRIVACY_RANGES.find((r) => r.value === range)?.value ?? DEFAULT_PRIVACY_RANGE;
}

export function privacyRangeToParams(range: PrivacyRange): URLSearchParams {
  return new URLSearchParams(range === DEFAULT_PRIVACY_RANGE ? {} : { range });
}

/**
 * The query for a range. Counts are kept per hour and a window counts the hours
 * that start inside it, so the window starts on a whole hour: the first column
 * is then complete instead of missing its first part.
 */
export function privacyQuery(range: PrivacyRange, now: number): Required<MetricsQuery> {
  const chosen = PRIVACY_RANGES.find((r) => r.value === range) ?? PRIVACY_RANGES[1];
  return {
    from: new Date(Math.floor((now - chosen.ms) / HOUR) * HOUR).toISOString(),
    to: new Date(now).toISOString(),
    interval: chosen.interval,
  };
}

/** What a kind is called on the page; a custom pattern keeps the name the app gave it. */
export function kindLabel(kind: string): { label: string; custom: boolean } {
  const label = BUILT_IN[kind];
  return label === undefined ? { label: kind, custom: true } : { label, custom: false };
}

export interface MatrixRow {
  key: string;
  label: string;
  /** A custom pattern's name, shown as code. */
  custom: boolean;
  /** The redact hook failed: shown in the warning colour. */
  warn: boolean;
  /** Everything of this row over the window. */
  total: number;
  /** One count per column. */
  values: number[];
}

export interface PrivacyMatrix {
  /** The start of each column, in epoch milliseconds. */
  times: number[];
  /** The length of a column in milliseconds. */
  step: number;
  rows: MatrixRow[];
  /** The largest count in any cell: the dots are sized against it. */
  max: number;
}

/**
 * Rows of kinds by columns of time. Kinds come most masked first, a failed
 * redact hook last; kinds the API does not break out per bucket share one
 * "Other kinds" row, so every column still adds up to its total.
 */
export function privacyMatrix(metrics: PrivacyMetrics): PrivacyMatrix {
  const step = INTERVAL_MS[metrics.interval];
  const times = bucketStarts(metrics.from, metrics.to, metrics.interval);
  const column = new Map(times.map((at, i) => [at, i]));
  const charted = new Set(metrics.series.flatMap((point) => Object.keys(point.kinds)));
  const ordered = metrics.kinds.filter((k) => charted.has(k.kind));
  const listed = [...ordered.filter((k) => k.kind !== REDACT_FAILED), ...ordered.filter((k) => k.kind === REDACT_FAILED)];

  const rows: MatrixRow[] = listed.map((k) => ({
    key: k.kind,
    ...kindLabel(k.kind),
    warn: k.kind === REDACT_FAILED,
    total: k.masked,
    values: times.map(() => 0),
  }));
  const byKind = new Map(rows.map((row) => [row.key, row]));
  const other: MatrixRow = { key: "", label: "Other kinds", custom: false, warn: false, total: 0, values: times.map(() => 0) };

  for (const point of metrics.series) {
    const index = column.get(Date.parse(point.at));
    if (index === undefined) {
      continue;
    }

    let broken = 0;
    for (const [kind, count] of Object.entries(point.kinds)) {
      const row = byKind.get(kind);
      if (row !== undefined) {
        row.values[index] = count;
        broken += count;
      }
    }

    other.values[index] = Math.max(0, point.masked - broken);
  }

  other.total = other.values.reduce((sum, value) => sum + value, 0);
  if (other.total > 0) {
    const failed = rows.findIndex((row) => row.warn);
    rows.splice(failed < 0 ? rows.length : failed, 0, other);
  }

  const max = Math.max(0, ...rows.flatMap((row) => row.values));
  return { times, step, rows, max };
}

/**
 * How strongly a cell is drawn: 0 for nothing, then 1 to 4. The square root
 * keeps small counts visible next to a large one, and size and shade both
 * carry the step, so it does not rest on colour alone.
 */
export function dotLevel(value: number, max: number): 0 | 1 | 2 | 3 | 4 {
  if (value <= 0 || max <= 0) {
    return 0;
  }

  return Math.min(4, Math.max(1, Math.ceil(Math.sqrt(value / max) * 4))) as 1 | 2 | 3 | 4;
}

/** The counts each dot size stands for, smallest first; a size no whole count reaches is left out. */
export function dotScale(max: number): { level: 1 | 2 | 3 | 4; from: number; to: number }[] {
  const scale: { level: 1 | 2 | 3 | 4; from: number; to: number }[] = [];
  let from = 1;
  for (const level of [1, 2, 3, 4] as const) {
    let to = Math.min(max, Math.floor((level * level * max) / 16));
    while (to < max && dotLevel(to + 1, max) <= level) {
      to++;
    }

    while (to >= from && dotLevel(to, max) > level) {
      to--;
    }

    if (to >= from) {
      scale.push({ level, from, to });
      from = to + 1;
    }
  }

  return scale;
}

export interface SpanNameRow {
  name: string;
  masked: number;
  /** Its share of the most masked span name, for a bar from 0 to 1. */
  share: number;
  kinds: { kind: string; label: string; custom: boolean; count: number }[];
}

/** The span names where values were masked, most first, with their kinds most first. */
export function spanNameRows(metrics: PrivacyMetrics): SpanNameRow[] {
  const top = Math.max(0, ...metrics.spanNames.map((n) => n.masked));
  return metrics.spanNames.map((n) => ({
    name: n.name,
    masked: n.masked,
    share: top > 0 ? n.masked / top : 0,
    kinds: Object.entries(n.kinds)
      .sort(([a, x], [b, y]) => y - x || (a < b ? -1 : 1))
      .map(([kind, count]) => ({ kind, ...kindLabel(kind), count })),
  }));
}

/** How many strings the redact hook failed on in the window, or 0. */
export function redactFailures(metrics: PrivacyMetrics): number {
  return metrics.kinds.find((k) => k.kind === REDACT_FAILED)?.masked ?? 0;
}
