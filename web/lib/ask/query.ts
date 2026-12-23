/**
 * Ask Pulse queries (docs/decisions/0023): the typed form a question takes
 * before it runs. Every field is a parameter of the traces API, so a query can
 * only ask what the parameterised query layer answers, and nothing here ever
 * becomes SQL. Queries come from the rule-based parser, from the address and
 * from the chips on the page, and each passes the same checks.
 */
import type { FeedbackFilter, SpanStatus, TraceFilterQuery, TraceQuery } from "@/lib/api/types";
import { FEEDBACK_FILTERS } from "@/lib/feedback";
import { formatCost, formatDuration } from "@/lib/format";

export type AskSort = "newest" | "slowest" | "costliest";
export type AskAnswer = "list" | "total";

export interface AskQuery {
  /** "90m", "24h" or "7d" back from now, or "today", "yesterday", "this-week" or "last-week". */
  window: string;
  status?: SpanStatus;
  provider?: string;
  model?: string;
  user?: string;
  session?: string;
  tags: string[];
  /** Part of the trace name. */
  name?: string;
  minDurationMs?: number;
  minCostUsd?: number;
  /** Traces whose answer people rated (docs/decisions/0051). */
  feedback?: FeedbackFilter;
  sort: AskSort;
  answer: AskAnswer;
  /** How many traces a list shows. */
  limit: number;
}

const MINUTE_MS = 60_000;
const HOUR_MS = 60 * MINUTE_MS;
const DAY_MS = 24 * HOUR_MS;

export const ASK_SORTS: readonly AskSort[] = ["newest", "slowest", "costliest"];
export const ASK_ANSWERS: readonly AskAnswer[] = ["list", "total"];
export const CALENDAR_WINDOWS = ["today", "yesterday", "this-week", "last-week"] as const;
/** Windows the page offers in its window chip, besides the one in use. */
export const WINDOW_CHOICES = ["1h", "24h", "7d", "30d", ...CALENDAR_WINDOWS] as const;

export const DEFAULT_WINDOW = "24h";
export const DEFAULT_LIMIT = 20;
export const MAX_LIMIT = 100;
export const MAX_TAGS = 10;
/** The API's longest window. */
export const MAX_WINDOW_MS = 92 * DAY_MS;
export const MAX_DURATION_MS = MAX_WINDOW_MS;
export const MAX_COST_USD = 1_000_000;
const MAX_PROVIDER = 64;
const MAX_MODEL = 128;
const MAX_TEXT = 256;
const MAX_TAG = 64;

export const DEFAULT_ASK: AskQuery = { window: DEFAULT_WINDOW, tags: [], sort: "newest", answer: "list", limit: DEFAULT_LIMIT };

const RELATIVE = /^([1-9]\d{0,5})([mhd])$/;
const UNIT_MS = { m: MINUTE_MS, h: HOUR_MS, d: DAY_MS } as const;

/** How far back a relative window reaches, or null for calendar windows and nonsense. */
export function windowLength(window: string): number | null {
  const match = RELATIVE.exec(window);
  if (match === null) {
    return null;
  }

  const ms = Number(match[1]) * UNIT_MS[match[2] as keyof typeof UNIT_MS];
  return ms <= MAX_WINDOW_MS ? ms : null;
}

export function isWindow(value: string): boolean {
  return (CALENDAR_WINDOWS as readonly string[]).includes(value) || windowLength(value) !== null;
}

/** A relative window for a length, in the largest whole unit: 90 minutes is "90m", 14 days "14d". */
export function relativeWindow(ms: number): string | null {
  if (!Number.isInteger(ms) || ms < MINUTE_MS || ms > MAX_WINDOW_MS || ms % MINUTE_MS !== 0) {
    return null;
  }

  return ms % DAY_MS === 0 && ms >= 2 * DAY_MS
    ? `${ms / DAY_MS}d`
    : ms % HOUR_MS === 0
      ? `${ms / HOUR_MS}h`
      : `${ms / MINUTE_MS}m`;
}

function localMidnight(ms: number, addDays = 0): number {
  const date = new Date(ms);
  return new Date(date.getFullYear(), date.getMonth(), date.getDate() + addDays).getTime();
}

/** The Monday that starts the week of `ms`, at local midnight. */
function weekStart(ms: number): number {
  const date = new Date(ms);
  return localMidnight(ms, -((date.getDay() + 6) % 7));
}

/**
 * The window as `[from, to)` at `now`. Calendar windows follow the browser's
 * time zone, which is the one the question was asked in.
 */
export function askWindowRange(window: string, now: number): { from: string; to: string } {
  const range = (from: number, to: number) => ({
    from: new Date(from).toISOString(),
    // The API wants a window that is not empty, even a second after midnight.
    to: new Date(Math.max(to, from + 1_000)).toISOString(),
  });
  const length = windowLength(window);
  if (length !== null) {
    return range(now - length, now);
  }

  switch (window) {
    case "today":
      return range(localMidnight(now), now);
    case "yesterday":
      return range(localMidnight(now, -1), localMidnight(now));
    case "this-week":
      return range(weekStart(now), now);
    case "last-week":
      return range(localMidnight(weekStart(now), -7), weekStart(now));
    default:
      return range(now - DAY_MS, now);
  }
}

const UNIT_NAMES = { m: "minute", h: "hour", d: "day" } as const;

/** "Last 24 hours", "Last hour", "Yesterday". */
export function windowLabel(window: string): string {
  switch (window) {
    case "today":
      return "Today";
    case "yesterday":
      return "Yesterday";
    case "this-week":
      return "This week";
    case "last-week":
      return "Last week";
  }

  const match = RELATIVE.exec(window);
  if (match === null || windowLength(window) === null) {
    return "Last 24 hours";
  }

  const count = Number(match[1]);
  const unit = UNIT_NAMES[match[2] as keyof typeof UNIT_NAMES];
  return count === 1 ? `Last ${unit}` : `Last ${count} ${unit}s`;
}

/** The window inside a sentence: "in the last 24 hours", "yesterday". */
export function windowPhrase(window: string): string {
  const label = windowLabel(window);
  return windowLength(window) !== null || !isWindow(window) ? `in the ${label.toLowerCase()}` : label.toLowerCase();
}

// --- Checks ----------------------------------------------------------------------------

/** A field that failed its check, with why. */
class Invalid {
  constructor(readonly message: string) {}
}

const CONTROL = /[\u0000-\u001f\u007f]/;

function text(max: number): (value: unknown) => string | Invalid {
  return (value) => {
    if (typeof value !== "string") {
      return new Invalid("must be text");
    }

    const trimmed = value.trim();
    if (trimmed === "" || trimmed.length > max || CONTROL.test(trimmed)) {
      return new Invalid(`must be 1 to ${max} characters, without control characters`);
    }

    return trimmed;
  };
}

function oneOf<T extends string>(values: readonly T[]): (value: unknown) => T | Invalid {
  return (value) =>
    typeof value === "string" && (values as readonly string[]).includes(value)
      ? (value as T)
      : new Invalid(`must be one of ${values.join(", ")}`);
}

function wholeNumber(min: number, max: number): (value: unknown) => number | Invalid {
  return (value) =>
    typeof value === "number" && Number.isInteger(value) && value >= min && value <= max
      ? value
      : new Invalid(`must be a whole number from ${min} to ${max}`);
}

const PROVIDER = /^[a-z0-9][a-z0-9_.-]*$/;

/** One check per field: the allow-list of what a query may say. */
const CHECKS = {
  window: (value: unknown) => (typeof value === "string" && isWindow(value) ? value : new Invalid("must be a window such as 24h, 7d or yesterday")),
  status: oneOf<SpanStatus>(["ok", "error"]),
  provider: (value: unknown) => {
    const checked = text(MAX_PROVIDER)(value);
    if (checked instanceof Invalid) {
      return checked;
    }

    const provider = checked.toLowerCase();
    return PROVIDER.test(provider) ? provider : new Invalid("must be a provider id such as openai");
  },
  model: text(MAX_MODEL),
  user: text(MAX_TEXT),
  session: text(MAX_TEXT),
  name: text(MAX_TEXT),
  tags: (value: unknown) => {
    if (!Array.isArray(value) || value.length > MAX_TAGS) {
      return new Invalid(`must be a list of at most ${MAX_TAGS} tags`);
    }

    const tags: string[] = [];
    for (const item of value) {
      const tag = text(MAX_TAG)(item);
      if (tag instanceof Invalid) {
        return tag;
      }

      if (!tags.includes(tag)) {
        tags.push(tag);
      }
    }

    return tags;
  },
  minDurationMs: wholeNumber(0, MAX_DURATION_MS),
  minCostUsd: (value: unknown) =>
    typeof value === "number" && Number.isFinite(value) && value >= 0 && value <= MAX_COST_USD
      ? value
      : new Invalid(`must be a number of US dollars from 0 to ${MAX_COST_USD}`),
  feedback: oneOf(FEEDBACK_FILTERS.map((filter) => filter.value)),
  sort: oneOf(ASK_SORTS),
  answer: oneOf(ASK_ANSWERS),
  limit: wholeNumber(1, MAX_LIMIT),
} satisfies Record<keyof AskQuery, (value: unknown) => unknown>;

type Field = keyof typeof CHECKS;
const FIELDS = Object.keys(CHECKS) as Field[];

export type AskValidation = { ok: true; query: AskQuery } | { ok: false; errors: string[] };

/**
 * Checks a query from anywhere (the parser, the address, a model later) against
 * the schema: only known fields, each of the right type and within the API's
 * limits. Missing fields take their defaults; anything else is an error.
 */
export function validateAskQuery(input: unknown): AskValidation {
  if (typeof input !== "object" || input === null || Array.isArray(input)) {
    return { ok: false, errors: ["A query is an object of fields."] };
  }

  const errors: string[] = [];
  const query: Record<string, unknown> = { ...DEFAULT_ASK, tags: [] };
  for (const [key, value] of Object.entries(input)) {
    if (!(FIELDS as string[]).includes(key)) {
      errors.push(`"${key}" is not a field Ask Pulse knows.`);
      continue;
    }

    if (value === undefined) {
      continue;
    }

    const checked = CHECKS[key as Field](value);
    if (checked instanceof Invalid) {
      errors.push(`"${key}" ${checked.message}.`);
    } else {
      query[key] = checked;
    }
  }

  return errors.length > 0 ? { ok: false, errors } : { ok: true, query: query as unknown as AskQuery };
}

/**
 * The query a model read from a question (docs/decisions/0029), checked again
 * here: the API returns the fields a question did not set as null. Null when
 * it does not pass.
 */
export function askFromReading(query: Record<string, unknown>): AskQuery | null {
  const fields = Object.fromEntries(Object.entries(query).filter(([, value]) => value !== null));
  const checked = validateAskQuery(fields);
  return checked.ok ? checked.query : null;
}

// --- The address ---------------------------------------------------------------------

const NUMERIC: readonly Field[] = ["minDurationMs", "minCostUsd", "limit"];

/** A query from the page's address. Fields that fail their check are left out, like unknown ones. */
export function askFromParams(params: Pick<URLSearchParams, "get" | "getAll">): AskQuery {
  const query: Record<string, unknown> = { ...DEFAULT_ASK, tags: [] };
  for (const field of FIELDS) {
    let value: unknown;
    if (field === "tags") {
      value = params.getAll("tag");
    } else {
      const raw = params.get(field);
      if (raw === null || raw.trim() === "") {
        continue;
      }

      value = NUMERIC.includes(field) ? (/^\d+(\.\d+)?$/.test(raw.trim()) ? Number(raw) : raw) : raw;
    }

    const checked = CHECKS[field](value);
    if (!(checked instanceof Invalid)) {
      query[field] = checked;
    }
  }

  return query as unknown as AskQuery;
}

/** The address for a query, without defaults so links stay short; the question goes first. */
export function askToParams(query: AskQuery, question?: string): URLSearchParams {
  const params = new URLSearchParams();
  const asked = question?.trim();
  if (asked) {
    params.set("q", asked);
  }

  for (const field of FIELDS) {
    const value = query[field];
    if (field === "tags") {
      for (const tag of query.tags) {
        params.append("tag", tag);
      }
    } else if (value !== undefined && value !== DEFAULT_ASK[field]) {
      params.set(field, String(value));
    }
  }

  return params;
}

/** The filters of a query over a window, as the trace list and the trace totals take them. */
export function askFilterQuery(query: AskQuery, range: { from: string; to: string }): TraceFilterQuery {
  return {
    from: range.from,
    to: range.to,
    status: query.status,
    provider: query.provider,
    model: query.model,
    user: query.user,
    session: query.session,
    name: query.name,
    tags: query.tags.length > 0 ? query.tags : undefined,
    minDurationMs: query.minDurationMs,
    minCostUsd: query.minCostUsd,
    feedback: query.feedback,
  };
}

/** The trace list request for a query over a window. */
export function askTraceQuery(query: AskQuery, range: { from: string; to: string }): TraceQuery {
  return { ...askFilterQuery(query, range), sort: query.sort === "newest" ? undefined : query.sort, limit: query.limit };
}

// --- Chips -----------------------------------------------------------------------------

const FEEDBACK_CHIPS: Readonly<Record<FeedbackFilter, string>> = {
  up: "Rated helpful",
  down: "Rated not helpful",
  any: "Rated",
  comment: "Rated with a comment",
};

/** One part of a query, as the page shows it. */
export interface AskChip {
  /** The field, or "tag:<name>" for one tag. */
  key: string;
  label: string;
}

/** The filters of a query that can be removed one by one (the window, order and answer are chosen instead). */
export function askChips(query: AskQuery): AskChip[] {
  const chips: AskChip[] = [];
  if (query.status) {
    chips.push({ key: "status", label: query.status === "error" ? "Failed" : "Succeeded" });
  }

  if (query.provider) {
    chips.push({ key: "provider", label: `Provider: ${query.provider}` });
  }

  if (query.model) {
    chips.push({ key: "model", label: `Model: ${query.model}` });
  }

  if (query.user) {
    chips.push({ key: "user", label: `User: ${query.user}` });
  }

  if (query.session) {
    chips.push({ key: "session", label: `Session: ${query.session}` });
  }

  if (query.name) {
    chips.push({ key: "name", label: `Name contains “${query.name}”` });
  }

  for (const tag of query.tags) {
    chips.push({ key: `tag:${tag}`, label: `Tag: ${tag}` });
  }

  if (query.minDurationMs !== undefined) {
    chips.push({ key: "minDurationMs", label: `Took ${formatDuration(query.minDurationMs)} or longer` });
  }

  if (query.minCostUsd !== undefined) {
    chips.push({ key: "minCostUsd", label: `Cost ${formatCost(query.minCostUsd)} or more` });
  }

  if (query.feedback) {
    chips.push({ key: "feedback", label: FEEDBACK_CHIPS[query.feedback] });
  }

  return chips;
}

/** The query without one chip's filter. */
export function withoutChip(query: AskQuery, key: string): AskQuery {
  if (key.startsWith("tag:")) {
    const tag = key.slice(4);
    return { ...query, tags: query.tags.filter((t) => t !== tag) };
  }

  const next = { ...query };
  switch (key) {
    case "status":
    case "provider":
    case "model":
    case "user":
    case "session":
    case "name":
    case "minDurationMs":
    case "minCostUsd":
    case "feedback":
      delete next[key];
      break;
  }

  return next;
}

export const SORT_LABELS: Readonly<Record<AskSort, string>> = {
  newest: "Newest first",
  slowest: "Slowest first",
  costliest: "Costliest first",
};

export const ANSWER_LABELS: Readonly<Record<AskAnswer, string>> = {
  list: "List the traces",
  total: "Total them",
};

/** A query as short phrases, for the palette's preview: "Failed", "Slowest first", "Yesterday". */
export function describeAsk(query: AskQuery): string[] {
  return [
    ...(query.answer === "total" ? ["Total"] : []),
    ...askChips(query).map((chip) => chip.label),
    ...(query.sort === "newest" ? [] : [SORT_LABELS[query.sort]]),
    windowLabel(query.window),
  ];
}
