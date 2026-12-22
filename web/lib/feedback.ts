import type { FeedbackFilter, Rating } from "@/lib/api/types";
import { rateText } from "@/lib/evals";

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
