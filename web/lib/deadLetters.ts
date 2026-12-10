/**
 * Words for a project's failed batches (docs/decisions/0041): batches Pulse
 * accepted but could not store. The list never holds their content, only what
 * failed, why, and how much was in them.
 */
import type { DeadLetter, DeadLetterPage, DeadLettersRetried } from "./api/types";
import { formatAgo, formatWhole, plural } from "./format";

/** Errors longer than this show their start, with the rest a click away. */
export const ERROR_PREVIEW = 140;

/** What was in a batch, without its content: "7 spans in 1 trace". */
export function batchContents(letter: DeadLetter): string {
  return letter.receivedAt === null ? "Unreadable batch" : `${plural(letter.spans, "span")} in ${plural(letter.traces, "trace")}`;
}

/** Why Pulse stopped trying. */
export function gaveUp(letter: DeadLetter): string {
  return letter.failures === 0 ? "Could not be read, so it was not retried" : `Failed ${plural(letter.failures, "time")}`;
}

/** The start of a long error, cut at a word; null when the whole error is short enough to show. */
export function errorPreview(error: string, max = ERROR_PREVIEW): string | null {
  if (error.length <= max) {
    return null;
  }

  const cut = error.slice(0, max);
  const space = cut.lastIndexOf(" ");
  return `${(space > max / 2 ? cut.slice(0, space) : cut).trimEnd()}…`;
}

/** What a retry did, for the notice after it; `all` when every batch was retried at once. */
export function retriedText(result: DeadLettersRetried, all: boolean): string {
  if (!all) {
    return "The batch went back to be stored. It shows up in Traces in a few seconds, or here again if it fails.";
  }

  const sent = `${result.retried === 1 ? "1 batch" : `${formatWhole(result.retried)} batches`} went back to be stored.`;
  if (result.remaining === 0) {
    return `${sent} They show up in Traces in a few seconds, or here again if they fail.`;
  }

  const left = result.remaining === 1 ? "1 is" : `${formatWhole(result.remaining)} are`;
  return `${sent} Pulse got busy, so ${left} still here: retry ${result.remaining === 1 ? "it" : "them"} in a minute.`;
}

/** The batches that failed after the limit was reached, which were only counted; null when there were none. */
export function notKeptText(page: DeadLetterPage, now: number): string | null {
  if (page.notKept === 0) {
    return null;
  }

  const count = page.notKept === 1 ? "1 more batch" : `${formatWhole(page.notKept)} more batches`;
  const last = page.lastNotKeptAt === null ? "" : `, the last ${formatAgo(page.lastNotKeptAt, now)}`;
  return `${count} failed after the first ${formatWhole(page.limit)} and ${page.notKept === 1 ? "was" : "were"} only counted, not kept${last}. Retry or delete the ones here to make room.`;
}

/** What deleting every batch does, for the dialog that asks first. */
export function deleteAllText(page: DeadLetterPage): string {
  const kept =
    page.total === 0
      ? ""
      : `${page.total === 1 ? "The batch here is" : `The ${formatWhole(page.total)} batches here are`} deleted for good; ${page.total === 1 ? "its" : "their"} spans were never stored. `;
  const counted = page.notKept === 0 ? "" : `The count of ${formatWhole(page.notKept)} not kept starts again from zero. `;
  return `${kept}${counted}This is recorded in the audit log.`;
}
