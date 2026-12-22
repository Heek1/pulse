/** What a person thought of an answer, in the shape of the feedback API (docs/api/ingest.md). */

import { Buffer } from "node:buffer";
import { log } from "./log.js";
import { type Masking, cut, maskedStart } from "./wire.js";

/** `"up"` or `"down"`; `"none"` takes a trace's feedback back. */
export type FeedbackRating = "up" | "down" | "none";

/** Characters of a comment the API keeps. */
export const MAX_COMMENT_LENGTH = 2_000;

const RATINGS: ReadonlySet<unknown> = new Set<FeedbackRating>(["up", "down", "none"]);
const TRACE_ID = /^[0-9a-f]{32}$/i;
const NO_TRACE = "0".repeat(32);

/** A request body for `POST /v1/feedback`. */
export interface WireFeedback {
  traceId: string;
  rating: FeedbackRating;
  comment?: string;
}

/**
 * The request body, or `undefined` when there is nothing to send. Values often come
 * straight from a web request, so a wrong one is reported, without repeating it in the
 * log, and never throws. The comment is masked before it is cut, and left out when
 * content capture is off.
 */
export function makeFeedback(
  traceId: unknown,
  rating: unknown,
  comment: unknown,
  options: { masking: Masking | null; captureContent: boolean },
): WireFeedback | undefined {
  if (traceId === undefined || traceId === null || traceId === "") {
    return undefined; // the answer was given outside a trace, or in one that is not recorded
  }

  if (typeof traceId !== "string" || !TRACE_ID.test(traceId) || traceId === NO_TRACE) {
    log.warn("feedback needs a trace id of 32 hex characters, from currentTraceId(); not sent");
    return undefined;
  }

  if (!RATINGS.has(rating)) {
    log.warn('a feedback rating must be "up", "down" or "none"; not sent');
    return undefined;
  }

  const feedback: WireFeedback = { traceId: traceId.toLowerCase(), rating: rating as FeedbackRating };
  if (comment === undefined || comment === null || rating === "none" || !options.captureContent) {
    return feedback;
  }

  if (typeof comment !== "string") {
    log.warn("a feedback comment must be text; the rating is sent without it");
    return feedback;
  }

  // Half a surrogate pair, which the API's JSON reader refuses, becomes U+FFFD.
  const wellFormed = Buffer.from(comment.trim(), "utf8").toString("utf8");
  const text = maskedStart(wellFormed, MAX_COMMENT_LENGTH, options.masking, {}).trim();
  if (text !== "") {
    feedback.comment = text.length > MAX_COMMENT_LENGTH ? `${cut(text, MAX_COMMENT_LENGTH - 1)}…` : text;
  }

  return feedback;
}
