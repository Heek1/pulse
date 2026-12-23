import type { FeedbackFilter, FeedbackMetrics, Rating } from "@/lib/api/types";
import { rateText } from "@/lib/evals";
import { plural } from "@/lib/format";
import { bucketStarts } from "@/lib/metrics";

const DAY_MS = 86_400_000;

/** What a thumb says about an answer (docs/decisions/0051). */
export function ratingLabel(rating: Rating): string {
  return rating === "up" ? "Helpful" : "Not helpful";
}

/** The choices of the traces list's feedback filter, after "Rated or not". */
export const FEEDBACK_FILTERS: readonly { value: FeedbackFilter; label: string }[] = [
  { value: "up", label: "Helpful" },
  { value: "down", label: "Not helpful" },
  { value: "any", label: "Rated" },
  { value: "comment", label: "With a comment" },
];

/** A filter read from an address or a menu; anything else is none. */
export function feedbackFilter(value: string | null | undefined): FeedbackFilter | undefined {
  return FEEDBACK_FILTERS.find((filter) => filter.value === value)?.value;
}

export interface Ratings {
  up: number;
  down: number;
}

/** Below this many ratings a share says little, so two are not compared (docs/decisions/0051). */
export const MIN_RATINGS_TO_COMPARE = 20;

/** The share of the rated answers that helped, such as "84%". */
export function helpfulShare({ up, down }: Ratings): string {
  return rateText(up, up + down);
}

/**
 * How the share of helpful answers differs between two sets of ratings: "same"
 * when the gap could well be chance (within 1.96 standard errors, the usual
 * 95% test of two proportions), since a few clicks swing a share a lot.
 */
export function compareRatings(newer: Ratings, older: Ratings): "more" | "less" | "same" {
  const n = newer.up + newer.down;
  const o = older.up + older.down;
  if (n === 0 || o === 0) {
    return "same";
  }

  const gap = newer.up / n - older.up / o;
  const pooled = (newer.up + older.up) / (n + o);
  const error = Math.sqrt(pooled * (1 - pooled) * (1 / n + 1 / o));
  return Math.abs(gap) <= 1.96 * error ? "same" : gap > 0 ? "more" : "less";
}

/** The last `days` days in UTC, today included, as the evaluators' results are counted. */
export function ratingsWindow(days: number, now: number): { from: string; to: string; interval: "1d" } {
  const today = Math.floor(now / DAY_MS) * DAY_MS;
  return { from: new Date(today - (days - 1) * DAY_MS).toISOString(), to: new Date(now).toISOString(), interval: "1d" };
}

/** What people thought, in a sentence, always with how many of them said so. */
export function ratingsText(metrics: Ratings & { comments: number }, days: number): string {
  const rated = metrics.up + metrics.down;
  const comments = metrics.comments === 0 ? "" : ` ${plural(metrics.comments, "rating")} came with a comment.`;
  return `People rated ${plural(rated, "answer")} of the last ${days} days and found ${helpfulShare(metrics)} helpful.${comments}`;
}

export interface RatedDays {
  times: number[];
  /** The share of the day's rated answers that helped, or null when nobody rated one. */
  shares: (number | null)[];
  counts: number[];
}

/** The window's days, each with its share and the number of ratings behind it. */
export function ratedDays(metrics: FeedbackMetrics): RatedDays {
  const byStart = new Map(metrics.series.map((point) => [Date.parse(point.at), point]));
  const times = bucketStarts(metrics.from, metrics.to, metrics.interval);
  const points = times.map((at) => byStart.get(at) ?? { up: 0, down: 0 });
  return {
    times,
    shares: points.map(({ up, down }) => (up + down === 0 ? null : up / (up + down))),
    counts: points.map(({ up, down }) => up + down),
  };
}
