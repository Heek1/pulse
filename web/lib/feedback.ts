import type { FeedbackFilter, Rating } from "@/lib/api/types";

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
