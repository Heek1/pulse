/**
 * The Heartbeat's model: recent traces grouped into beats a few seconds long.
 * A beat is as tall as its traffic, coloured by how slow it was for this
 * project, and red when a request failed. Seconds without traffic stay flat.
 * See docs/decisions/0020-heartbeat.md.
 */
import type { Trace } from "./api/types";
import { ecg } from "./ecg";

/** Each beat covers this much time. */
export const BEAT_MS = 5_000;

/** Columns of dots per beat: enough for the P wave, the spike and the T wave. */
export const COLS_PER_BEAT = 12;

/** One column of dots covers this much time. */
export const COLUMN_MS = BEAT_MS / COLS_PER_BEAT;

/**
 * The strip ends this far behind the clock. The list is read every 5 seconds
 * and spans take a moment to arrive, so a beat is complete by the time it
 * scrolls in instead of growing on screen.
 */
export const DELAY_MS = 10_000;

/** The readout counts requests over this window. */
export const RATE_WINDOW_MS = 60_000;

export interface Beat {
  /** Whole beats since the epoch: the beat covers [slot × BEAT_MS, (slot + 1) × BEAT_MS). */
  slot: number;
  /** Failures first, then the slowest: the first is the one a click opens. */
  traces: Trace[];
  errors: number;
  /** The slowest measured duration, null when none was measured. */
  slowestMs: number | null;
}

function startOf(trace: Trace): number {
  return Date.parse(trace.startedAt);
}

/** Failures before successes, slow before fast, unmeasured last. */
function byConcern(a: Trace, b: Trace): number {
  if (a.status !== b.status) {
    return a.status === "error" ? -1 : 1;
  }

  return (b.durationMs ?? -1) - (a.durationMs ?? -1);
}

/** The traces grouped into beats, keyed by slot. */
export function groupBeats(traces: readonly Trace[]): Map<number, Beat> {
  const beats = new Map<number, Beat>();
  for (const trace of traces) {
    const start = startOf(trace);
    if (!Number.isFinite(start)) {
      continue;
    }

    const slot = Math.floor(start / BEAT_MS);
    const beat = beats.get(slot) ?? { slot, traces: [], errors: 0, slowestMs: null };
    beat.traces.push(trace);
    if (trace.status === "error") {
      beat.errors += 1;
    }

    if (trace.durationMs !== null) {
      beat.slowestMs = Math.max(beat.slowestMs ?? 0, trace.durationMs);
    }

    beats.set(slot, beat);
  }

  for (const beat of beats.values()) {
    beat.traces.sort(byConcern);
  }

  return beats;
}

/** A beat's height as a share of the strip: one request reaches halfway, eight or more fill it. */
export function beatHeight(count: number): number {
  if (count <= 0) {
    return 0;
  }

  return 0.5 + 0.5 * Math.min(1, Math.log2(count) / 3);
}

function median(values: number[]): number | null {
  if (values.length === 0) {
    return null;
  }

  const sorted = [...values].sort((a, b) => a - b);
  const middle = Math.floor(sorted.length / 2);
  return sorted.length % 2 === 1 ? sorted[middle]! : (sorted[middle - 1]! + sorted[middle]!) / 2;
}

/** The median measured duration: what "usual speed" means for these traces. */
export function usualDuration(traces: readonly Trace[]): number | null {
  return median(traces.flatMap((t) => (t.durationMs === null ? [] : [t.durationMs])));
}

/**
 * How slow a duration is next to the usual one, from 0 (up to 1.25 times the
 * usual) to 1 (2.5 times the usual or slower).
 */
export function slowness(ms: number | null, usual: number | null): number {
  if (ms === null || usual === null || !(usual > 0)) {
    return 0;
  }

  return Math.min(1, Math.max(0, (ms / usual - 1.25) / 1.25));
}

/** "#rrggbb" a share t of the way from a to b. */
export function mixHex(a: string, b: string, t: number): string {
  const channel = (hex: string, i: number) => Number.parseInt(hex.slice(1 + 2 * i, 3 + 2 * i), 16);
  const share = Math.min(1, Math.max(0, t));
  let out = "#";
  for (let i = 0; i < 3; i++) {
    const value = Math.round(channel(a, i) + (channel(b, i) - channel(a, i)) * share);
    out += value.toString(16).padStart(2, "0");
  }

  return out;
}

export interface Run {
  /** Highest lit row (0 is the top). */
  top: number;
  /** Lowest lit row. */
  bottom: number;
  /** The beat the column belongs to, if it had traffic. */
  slot: number | null;
}

export interface StripRows {
  rows: number;
  /** Row of the flat line. */
  baseline: number;
}

const SAMPLES = 12;

/**
 * The rows one column lights, by the rule of the static ECG: every row between
 * the lowest and highest point of the curve within the column, so the spike
 * becomes a solid vertical run. `col` counts columns since the epoch.
 */
export function columnRun(col: number, beats: ReadonlyMap<number, Beat>, { rows, baseline }: StripRows): Run {
  const slot = Math.floor(col / COLS_PER_BEAT);
  const beat = beats.get(slot);
  if (beat === undefined) {
    return { top: baseline, bottom: baseline, slot: null };
  }

  const amplitude = baseline * beatHeight(beat.traces.length);
  let low = Infinity;
  let high = -Infinity;
  for (let s = 0; s <= SAMPLES; s++) {
    // Stay inside this beat: its neighbours draw their own halves of the boundary column.
    const x = Math.min(Math.max(col - 0.5 + s / SAMPLES, slot * COLS_PER_BEAT), (slot + 1) * COLS_PER_BEAT);
    const y = baseline - ecg(x / COLS_PER_BEAT) * amplitude;
    low = Math.min(low, y);
    high = Math.max(high, y);
  }

  return {
    top: Math.max(0, Math.round(low)),
    bottom: Math.min(rows - 1, Math.round(high)),
    slot,
  };
}

export interface Readout {
  count: number;
  errors: number;
  medianMs: number | null;
}

/** Requests, failures and the median duration over the window that ends at `end`. */
export function readout(traces: readonly Trace[], end: number, windowMs = RATE_WINDOW_MS): Readout {
  const recent = traces.filter((t) => {
    const start = startOf(t);
    return start > end - windowMs && start <= end;
  });
  return {
    count: recent.length,
    errors: recent.filter((t) => t.status === "error").length,
    medianMs: usualDuration(recent),
  };
}

/** Whether any trace started within [from, to]. */
export function hasTraffic(traces: readonly Trace[], from: number, to: number): boolean {
  return traces.some((t) => {
    const start = startOf(t);
    return start >= from && start <= to;
  });
}
