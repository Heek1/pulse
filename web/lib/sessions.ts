import type { SessionFilterQuery, SessionQuery, SessionSort, SessionTotals, SpanStatus } from "@/lib/api/types";
import { formatCost, formatWhole } from "@/lib/format";
import { DEFAULT_RANGE, RANGES, type TraceRange } from "@/lib/traceFilters";

/** The orders the Sessions page offers; only the first has further pages (docs/decisions/0049). */
export const SESSION_SORTS: readonly { value: SessionSort; label: string }[] = [
  { value: "recent", label: "Latest activity" },
  { value: "busiest", label: "Most traces" },
  { value: "costliest", label: "Highest cost" },
];

/** The longest user or session ref the API accepts. */
export const MAX_REF = 256;

export const SESSIONS_PAGE = 50;

export interface SessionsView {
  range: TraceRange;
  sort: SessionSort;
  status?: SpanStatus;
  user?: string;
}

export const DEFAULT_SESSIONS_VIEW: SessionsView = { range: DEFAULT_RANGE, sort: "recent" };

/** Reads the list's view from the page's query string; anything unknown is ignored. */
export function sessionsViewFromParams(params: Pick<URLSearchParams, "get">): SessionsView {
  const status = params.get("status");
  const user = params.get("user")?.trim().slice(0, MAX_REF);
  return {
    range: RANGES.find((r) => r.value === params.get("range"))?.value ?? DEFAULT_RANGE,
    sort: SESSION_SORTS.find((s) => s.value === params.get("sort"))?.value ?? "recent",
    status: status === "ok" || status === "error" ? status : undefined,
    user: user || undefined,
  };
}

/** The query string of a view, without defaults, so links stay short. */
export function sessionsViewToParams(view: SessionsView): URLSearchParams {
  const params = new URLSearchParams();
  if (view.range !== DEFAULT_RANGE) {
    params.set("range", view.range);
  }

  if (view.sort !== "recent") {
    params.set("sort", view.sort);
  }

  if (view.status) {
    params.set("status", view.status);
  }

  if (view.user) {
    params.set("user", view.user);
  }

  return params;
}

function href(projectId: string, params: URLSearchParams): string {
  const query = params.toString();
  return `/projects/${encodeURIComponent(projectId)}/sessions${query ? `?${query}` : ""}`;
}

export function sessionsHref(projectId: string, view: Partial<SessionsView> = {}): string {
  return href(projectId, sessionsViewToParams({ ...DEFAULT_SESSIONS_VIEW, ...view }));
}

/** Link to one session. The list's view stays in the address, for the way back. */
export function sessionHref(projectId: string, sessionRef: string, view: Partial<SessionsView> = {}): string {
  const params = sessionsViewToParams({ ...DEFAULT_SESSIONS_VIEW, ...view });
  params.set("session", sessionRef);
  return href(projectId, params);
}

export function sessionFilterQuery(view: SessionsView, window: { from: string; to: string }): SessionFilterQuery {
  return { from: window.from, to: window.to, status: view.status, user: view.user };
}

export function sessionQuery(view: SessionsView, window: { from: string; to: string }, cursor?: string): SessionQuery {
  return { ...sessionFilterQuery(view, window), sort: view.sort, limit: SESSIONS_PAGE, cursor };
}

/** What the count above the list counts: "sessions with a failed trace in the last 24 hours". */
export function sessionsCounted(sessions: number, view: SessionsView, rangeLabel: string): string {
  const which = view.status === "error" ? " with a failed trace" : view.status === "ok" ? " without a failed trace" : "";
  return `${sessions === 1 ? "session" : "sessions"}${which} in the last ${rangeLabel}`;
}

/** The sentence under the count: how long sessions are, how many had a failure, and what they cost. */
export function sessionsSummary(totals: SessionTotals, view: SessionsView): string {
  if (totals.sessions === 0) {
    return "";
  }

  const each = totals.traces / totals.sessions;
  const average = new Intl.NumberFormat("en-US", { maximumFractionDigits: 1 }).format(each);
  const parts = [`${average} ${average === "1" ? "trace" : "traces"} each on average.`];
  if (view.status === undefined) {
    parts.push(
      totals.errorSessions === 0
        ? "None had a failed trace."
        : `${formatWhole(totals.errorSessions)} had a failed trace (${share(totals.errorSessions / totals.sessions)}).`,
    );
  }

  parts.push(`${formatCost(totals.costUsd / totals.sessions)} a session, ${formatCost(totals.costUsd)} in all.`);
  return parts.join(" ");
}

function share(value: number): string {
  const percent = value * 100;
  return percent < 0.1 ? "<0.1%" : `${percent.toFixed(percent < 10 ? 1 : 0)}%`;
}

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;

/** The pause before a turn, once it is long enough to say something: "12 min later". */
export function pauseText(previousEnd: string | null, start: string): string | null {
  const pause = previousEnd === null ? 0 : Date.parse(start) - Date.parse(previousEnd);
  if (pause < 2 * MINUTE) {
    return null;
  }

  if (pause < HOUR) {
    return `${Math.floor(pause / MINUTE)} min later`;
  }

  if (pause < 2 * DAY) {
    return `${Math.floor(pause / HOUR)} h later`;
  }

  return `${Math.floor(pause / DAY)} days later`;
}
