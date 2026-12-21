/**
 * Number, time and money formats used across the dashboard. Every function
 * takes an explicit locale so results are stable in tests; pages pass
 * undefined to use the reader's own locale.
 */

const SECOND = 1_000;
const MINUTE = 60 * SECOND;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;

/** US dollars: "$0", "<$0.0001", "$0.0042", "$0.124", "$12.50", "$1,234". */
export function formatCost(usd: number, locale?: string): string {
  if (usd === 0) {
    return "$0";
  }

  if (Math.abs(usd) < 0.0001) {
    return "<$0.0001";
  }

  const size = Math.abs(usd);
  const options: Intl.NumberFormatOptions =
    size >= 100
      ? { maximumFractionDigits: 0 }
      : size >= 1
        ? { minimumFractionDigits: 2, maximumFractionDigits: 2 }
        : size >= 0.01
          ? { minimumFractionDigits: 2, maximumFractionDigits: 3 }
          : { maximumSignificantDigits: 2 };
  return `$${new Intl.NumberFormat(locale ?? "en-US", options).format(usd)}`;
}

/** Durations: "0.4 ms", "842 ms", "1.84 s", "12.3 s", "2m 05s", "1h 02m". */
export function formatDuration(ms: number): string {
  if (ms <= 0) {
    return "0 ms";
  }

  if (ms < 1) {
    return `${ms.toFixed(1)} ms`;
  }

  // 999.6 ms would round to "1000 ms".
  if (ms < SECOND - 0.5) {
    return `${Math.round(ms)} ms`;
  }

  if (ms < 10 * SECOND) {
    return `${(ms / SECOND).toFixed(2)} s`;
  }

  if (ms < MINUTE) {
    return `${(ms / SECOND).toFixed(1)} s`;
  }

  if (ms < HOUR) {
    const minutes = Math.floor(ms / MINUTE);
    return `${minutes}m ${String(Math.floor((ms % MINUTE) / SECOND)).padStart(2, "0")}s`;
  }

  const hours = Math.floor(ms / HOUR);
  return `${hours}h ${String(Math.floor((ms % HOUR) / MINUTE)).padStart(2, "0")}m`;
}

/** Counts: "842", "12,480", "184k", "1.23M". */
export function formatCount(value: number, locale?: string): string {
  if (Math.abs(value) < 100_000) {
    return new Intl.NumberFormat(locale ?? "en-US").format(value);
  }

  return new Intl.NumberFormat(locale ?? "en-US", { notation: "compact", maximumSignificantDigits: 3 })
    .format(value)
    .replace("K", "k");
}

/** A count in full, never shortened: "184,213". For a total that is the point of its line. */
export function formatWhole(value: number, locale?: string): string {
  return new Intl.NumberFormat(locale ?? "en-US", { maximumFractionDigits: 0 }).format(value);
}

/** How long ago: "just now", "45 s ago", "12 min ago", "3 h ago", "6 d ago", then the date. */
export function formatAgo(iso: string, now: number, locale?: string): string {
  const then = Date.parse(iso);
  const elapsed = now - then;
  if (elapsed < 5 * SECOND) {
    return "just now";
  }

  if (elapsed < MINUTE) {
    return `${Math.floor(elapsed / SECOND)} s ago`;
  }

  if (elapsed < HOUR) {
    return `${Math.floor(elapsed / MINUTE)} min ago`;
  }

  if (elapsed < DAY) {
    return `${Math.floor(elapsed / HOUR)} h ago`;
  }

  if (elapsed < 7 * DAY) {
    return `${Math.floor(elapsed / DAY)} d ago`;
  }

  return formatDate(iso, locale);
}

/** A calendar date: "2 Dec 2026". */
export function formatDate(iso: string, locale?: string, timeZone?: string): string {
  return new Intl.DateTimeFormat(locale ?? "en-GB", { day: "numeric", month: "short", year: "numeric", timeZone }).format(
    new Date(iso),
  );
}

/** A moment to the second: "2 Dec 2026, 12:00:05". */
export function formatDateTime(iso: string, locale?: string, timeZone?: string): string {
  return new Intl.DateTimeFormat(locale ?? "en-GB", {
    day: "numeric",
    month: "short",
    year: "numeric",
    hour: "2-digit",
    minute: "2-digit",
    second: "2-digit",
    hourCycle: "h23",
    timeZone,
  }).format(new Date(iso));
}

/** A time of day to the second: "12:00:05". */
export function formatTime(iso: string, locale?: string, timeZone?: string): string {
  return new Intl.DateTimeFormat(locale ?? "en-GB", { hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23", timeZone }).format(
    new Date(iso),
  );
}

/** The first characters of a hex id, enough to tell traces apart at a glance. */
export function shortId(id: string, length = 8): string {
  return id.slice(0, length);
}

/** "1 key", "3 keys". */
export function plural(count: number, one: string, many = `${one}s`): string {
  return `${formatCount(count)} ${count === 1 ? one : many}`;
}
