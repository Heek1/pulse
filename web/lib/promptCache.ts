/**
 * What the provider's prompt cache did for a call or a set of calls, in words
 * (docs/decisions/0042). Cached tokens are a part of the input tokens.
 */
import { formatCost, formatCount } from "./format";

export interface CacheUse {
  read: number;
  written: number;
  /** What the cache saved against the plain input price; negative when it wrote more than it read. */
  savedUsd: number;
}

interface CacheFields {
  cacheReadTokens?: number | null;
  cacheWriteTokens?: number | null;
  cacheSavedUsd?: number | null;
}

/** The cache use of a span or of added-up calls; null when nothing was read from or written to the cache. */
export function cacheUse(source: CacheFields): CacheUse | null {
  const read = source.cacheReadTokens ?? 0;
  const written = source.cacheWriteTokens ?? 0;
  return read === 0 && written === 0 ? null : { read, written, savedUsd: source.cacheSavedUsd ?? 0 };
}

/** "1,400 read", "300 written" or "1,200 read, 300 written". */
export function cacheTokensText(use: CacheUse): string {
  return [use.read > 0 ? `${formatCount(use.read)} read` : null, use.written > 0 ? `${formatCount(use.written)} written` : null]
    .filter((part) => part !== null)
    .join(", ");
}

/** "saved $0.0027" or "cost $0.0007 more"; null when the cache made no difference. */
export function cacheSavingText(use: CacheUse): string | null {
  if (use.savedUsd === 0) {
    return null;
  }

  return use.savedUsd > 0 ? `saved ${formatCost(use.savedUsd)}` : `cost ${formatCost(-use.savedUsd)} more`;
}
