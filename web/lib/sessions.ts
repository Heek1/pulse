import type { SessionFilterQuery, SessionQuery, SessionSort, SessionTotals } from "@/lib/api/types";
import { formatCost, formatWhole } from "@/lib/format";
import { groupViewFromParams, groupViewToParams, shareText, type GroupView, type SortOption } from "@/lib/groupView";
import { DEFAULT_RANGE } from "@/lib/traceFilters";

/** The orders the Sessions page offers; only the first has further pages (docs/decisions/0049). */
export const SESSION_SORTS: readonly SortOption<SessionSort>[] = [
  { value: "recent", label: "Latest activity" },
  { value: "busiest", label: "Most traces" },
  { value: "costliest", label: "Highest cost" },
];

export const SESSIONS_PAGE = 50;

export type SessionsView = GroupView<SessionSort>;

export const DEFAULT_SESSIONS_VIEW: SessionsView = { range: DEFAULT_RANGE, sort: "recent" };

export const sessionsViewFromParams = (params: Pick<URLSearchParams, "get">): SessionsView => groupViewFromParams(params, SESSION_SORTS);

export const sessionsViewToParams = (view: SessionsView): URLSearchParams => groupViewToParams(view, SESSION_SORTS);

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
        : `${formatWhole(totals.errorSessions)} had a failed trace (${shareText(totals.errorSessions / totals.sessions)}).`,
    );
  }

  parts.push(`${formatCost(totals.costUsd / totals.sessions)} a session, ${formatCost(totals.costUsd)} in all.`);
  return parts.join(" ");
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
