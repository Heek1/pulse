import type { FeedbackFilter, SpanStatus, Trace, TraceFilterQuery, TraceQuery } from "@/lib/api/types";
import { DEMO } from "@/lib/demo/mode";
import { feedbackFilter } from "@/lib/feedback";

/** Time windows the traces list offers, newest first. */
export const RANGES = [
  { value: "1h", label: "1 hour", ms: 3_600_000 },
  { value: "24h", label: "24 hours", ms: 86_400_000 },
  { value: "7d", label: "7 days", ms: 7 * 86_400_000 },
  { value: "30d", label: "30 days", ms: 30 * 86_400_000 },
] as const;

export type TraceRange = (typeof RANGES)[number]["value"];

export const DEFAULT_RANGE: TraceRange = "24h";

/** The API accepts up to 10 tags; longer values are not names anyone typed. */
const MAX_TAGS = 10;
const MAX_TEXT = 200;
/** The longest prompt name and version the API accepts. */
const MAX_PROMPT = 128;
const MAX_PROMPT_VERSION = 64;

export interface TraceFilters {
  range: TraceRange;
  status?: SpanStatus;
  model?: string;
  name?: string;
  user?: string;
  session?: string;
  /** Traces with a model call made with this prompt (docs/decisions/0048). */
  prompt?: string;
  /** Narrows `prompt` to one of its versions; ignored without it. */
  promptVersion?: string;
  /** Traces whose answer somebody rated (docs/decisions/0051). */
  feedback?: FeedbackFilter;
  tags: string[];
}

function text(value: string | null): string | undefined {
  const trimmed = value?.trim();
  return trimmed ? trimmed.slice(0, MAX_TEXT) : undefined;
}

/** Reads filters from the page's query string; anything unknown is ignored. */
export function filtersFromParams(params: Pick<URLSearchParams, "get" | "getAll">): TraceFilters {
  const range = RANGES.find((r) => r.value === params.get("range"))?.value ?? DEFAULT_RANGE;
  const status = params.get("status");
  const tags = [...new Set(params.getAll("tag").map((tag) => text(tag)).filter((tag) => tag !== undefined))];
  const prompt = text(params.get("prompt"))?.slice(0, MAX_PROMPT);
  return {
    range,
    status: status === "ok" || status === "error" ? status : undefined,
    model: text(params.get("model")),
    name: text(params.get("name")),
    user: text(params.get("user")),
    session: text(params.get("session")),
    prompt,
    // A version belongs to a prompt: the API refuses one alone.
    promptVersion: prompt === undefined ? undefined : text(params.get("promptVersion"))?.slice(0, MAX_PROMPT_VERSION),
    feedback: feedbackFilter(params.get("feedback")),
    tags: tags.slice(0, MAX_TAGS),
  };
}

/** The query string for a set of filters, without defaults, so links stay short. */
export function filtersToParams(filters: TraceFilters): URLSearchParams {
  const params = new URLSearchParams();
  if (filters.range !== DEFAULT_RANGE) {
    params.set("range", filters.range);
  }

  for (const key of ["status", "model", "name", "user", "session", "feedback", "prompt"] as const) {
    const value = filters[key];
    if (value) {
      params.set(key, value);
    }
  }

  if (filters.prompt && filters.promptVersion) {
    params.set("promptVersion", filters.promptVersion);
  }

  for (const tag of filters.tags) {
    params.append("tag", tag);
  }

  return params;
}

/** A stable key for a set of filters: equal filters give equal keys. */
export function filtersKey(filters: TraceFilters): string {
  return filtersToParams(filters).toString();
}

export function hasNarrowingFilters(filters: TraceFilters): boolean {
  return Boolean(
    filters.status ||
    filters.model ||
    filters.name ||
    filters.user ||
    filters.session ||
    filters.prompt ||
    filters.feedback ||
    filters.tags.length,
  );
}

/** The window `[now - range, now)`, frozen so every page of one list reads the same window. */
export function windowFor(range: TraceRange, now: number): { from: string; to: string } {
  const ms = RANGES.find((r) => r.value === range)?.ms ?? RANGES[1].ms;
  return { from: new Date(now - ms).toISOString(), to: new Date(now).toISOString() };
}

/** Which traces the filters pick in a window, as the list and the export read them. */
export function traceFilterQuery(filters: TraceFilters, window: { from: string; to: string }): TraceFilterQuery {
  return {
    from: window.from,
    to: window.to,
    status: filters.status,
    model: filters.model,
    name: filters.name,
    user: filters.user,
    session: filters.session,
    prompt: filters.prompt,
    promptVersion: filters.prompt ? filters.promptVersion : undefined,
    feedback: filters.feedback,
    tags: filters.tags.length > 0 ? filters.tags : undefined,
  };
}

export function traceQuery(filters: TraceFilters, window: { from: string; to: string }, cursor?: string): TraceQuery {
  return { ...traceFilterQuery(filters, window), limit: 50, cursor };
}

/** Newest first, then by id: the order the API pages in. */
export function compareTraces(a: Trace, b: Trace): number {
  if (a.startedAt !== b.startedAt) {
    return Date.parse(b.startedAt) - Date.parse(a.startedAt);
  }

  return a.traceId < b.traceId ? 1 : a.traceId > b.traceId ? -1 : 0;
}

/**
 * Merges a fresh first page into the list already shown: new traces are added,
 * traces seen before are replaced (a trace still receiving spans changes), and
 * the order stays newest first. Returns the ids that were not there before.
 */
export function mergeTraces(shown: Trace[], fresh: Trace[]): { items: Trace[]; added: string[] } {
  const byId = new Map(shown.map((trace) => [trace.traceId, trace]));
  const added: string[] = [];
  for (const trace of fresh) {
    if (!byId.has(trace.traceId)) {
      added.push(trace.traceId);
    }

    byId.set(trace.traceId, trace);
  }

  return { items: [...byId.values()].sort(compareTraces), added };
}

/** Link to one trace; `at` lets the API read only the days around its start. */
export function traceHref(projectId: string, trace: Pick<Trace, "traceId" | "startedAt">): string {
  return traceIdHref(projectId, trace.traceId, trace.startedAt);
}

/**
 * Link to a trace by its id, with its start when known. The static demo has one
 * page for every trace, which reads the id from the address (decision 0021).
 */
export function traceIdHref(projectId: string, traceId: string, at?: string): string {
  const project = `/projects/${encodeURIComponent(projectId)}/traces`;
  const when = at === undefined ? "" : `at=${encodeURIComponent(at)}`;
  if (DEMO) {
    return `${project}/view?id=${encodeURIComponent(traceId)}${when ? `&${when}` : ""}`;
  }

  return `${project}/${encodeURIComponent(traceId)}${when ? `?${when}` : ""}`;
}

/** Link to the traces list with filters, for tags, users and sessions shown elsewhere. */
export function tracesHref(projectId: string, filters: Partial<TraceFilters> = {}): string {
  const params = filtersToParams({ range: DEFAULT_RANGE, tags: [], ...filters });
  const query = params.toString();
  return `/projects/${encodeURIComponent(projectId)}/traces${query ? `?${query}` : ""}`;
}

const LIST_KEY = "pulse:traces-list";

/** Remembers the list, session or error a trace was opened from, filters included, for the way back. */
export function rememberListHref(href: string): void {
  try {
    sessionStorage.setItem(LIST_KEY, href);
  } catch {
    // Storage can be unavailable (private mode, quotas); the plain list is fine.
  }
}

/** What a trace was opened from, in a word for the way back: a session's conversation, an error, or the traces list. */
export function listNameOf(href: string): "Session" | "Error" | "Traces" {
  const page = /^\/projects\/[^/]+\/(sessions|errors)\?/.exec(href)?.[1];
  return page === "sessions" ? "Session" : page === "errors" ? "Error" : "Traces";
}

/** The list, session or error a trace of this project was opened from, or the plain list. */
export function listHrefFor(projectId: string): string {
  const plain = tracesHref(projectId);
  const others = ["sessions", "errors"].map((page) => `/projects/${encodeURIComponent(projectId)}/${page}?`);
  try {
    const saved = sessionStorage.getItem(LIST_KEY);
    return saved !== null && (saved === plain || saved.startsWith(`${plain}?`) || others.some((page) => saved.startsWith(page)))
      ? saved
      : plain;
  } catch {
    return plain;
  }
}
