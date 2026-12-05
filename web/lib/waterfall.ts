import type { Span, Trace } from "@/lib/api/types";
import { formatDuration } from "@/lib/format";

export interface WaterfallRow {
  span: Span;
  /** Position in the full span list, which stays stable while rows collapse. */
  index: number;
  hasChildren: boolean;
  /** Start and width as percentages of the trace's time span. */
  offset: number;
  width: number;
}

export interface Timeline {
  startMs: number;
  totalMs: number;
}

/** A bar narrower than this would vanish; very short spans still show a sliver. */
const MIN_WIDTH = 0.4;

/** The time the waterfall spans: from the earliest start to the latest end. */
export function timeline(trace: Pick<Trace, "startedAt" | "endedAt">, spans: Span[]): Timeline {
  let start = Date.parse(trace.startedAt);
  let end = trace.endedAt ? Date.parse(trace.endedAt) : start;
  for (const span of spans) {
    start = Math.min(start, Date.parse(span.startedAt));
    end = Math.max(end, Date.parse(span.endedAt));
  }

  return { startMs: start, totalMs: Math.max(end - start, 1) };
}

/**
 * The rows to draw. Spans arrive depth-first with their depth, so a span's
 * descendants are the spans after it with a greater depth; those of a
 * collapsed span are skipped.
 */
export function waterfallRows(spans: Span[], collapsed: ReadonlySet<string>, line: Timeline): WaterfallRow[] {
  const rows: WaterfallRow[] = [];
  let hideBelow = Number.POSITIVE_INFINITY;
  spans.forEach((span, index) => {
    if (span.depth > hideBelow) {
      return;
    }

    hideBelow = Number.POSITIVE_INFINITY;
    const next = spans[index + 1];
    const hasChildren = next !== undefined && next.depth > span.depth;
    if (hasChildren && collapsed.has(span.spanId)) {
      hideBelow = span.depth;
    }

    const startOffset = ((Date.parse(span.startedAt) - line.startMs) / line.totalMs) * 100;
    const offset = Math.min(Math.max(startOffset, 0), 100 - MIN_WIDTH);
    const width = Math.min(Math.max((span.durationMs / line.totalMs) * 100, MIN_WIDTH), 100 - offset);
    rows.push({ span, index, hasChildren, offset, width });
  });
  return rows;
}

/** Spans that have children, for "collapse all". */
export function parentIds(spans: Span[]): string[] {
  return spans.filter((span, index) => (spans[index + 1]?.depth ?? -1) > span.depth).map((span) => span.spanId);
}

/** Five evenly spaced labels for the time axis. */
export function timeTicks(totalMs: number): { at: number; label: string }[] {
  return [0, 25, 50, 75, 100].map((at) => ({ at, label: formatDuration((totalMs * at) / 100) }));
}
