import type { UserFilterQuery, UserQuery, UserSort, UserTotals } from "@/lib/api/types";
import { formatCost, formatWhole, plural } from "@/lib/format";
import { groupViewFromParams, groupViewToParams, shareText, type GroupView, type SortOption } from "@/lib/groupView";
import { DEFAULT_RANGE } from "@/lib/traceFilters";

/** The orders the Users page offers; only the last has further pages (docs/decisions/0052). */
export const USER_SORTS: readonly SortOption<UserSort>[] = [
  { value: "costliest", label: "Highest cost" },
  { value: "busiest", label: "Most traces" },
  { value: "failing", label: "Most failures" },
  { value: "recent", label: "Latest activity" },
];

export const USERS_PAGE = 50;

/** From this many users on, a tenth of them is a group worth a sentence. */
const MIN_USERS_FOR_TOP = 20;

export type UsersView = GroupView<UserSort>;

export const DEFAULT_USERS_VIEW: UsersView = { range: DEFAULT_RANGE, sort: "costliest" };

export const usersViewFromParams = (params: Pick<URLSearchParams, "get">): UsersView => groupViewFromParams(params, USER_SORTS);

export const usersViewToParams = (view: UsersView): URLSearchParams => groupViewToParams(view, USER_SORTS);

export function usersHref(projectId: string, view: Partial<UsersView> = {}): string {
  const query = usersViewToParams({ ...DEFAULT_USERS_VIEW, ...view }).toString();
  return `/projects/${encodeURIComponent(projectId)}/users${query ? `?${query}` : ""}`;
}

export function userFilterQuery(view: UsersView, window: { from: string; to: string }): UserFilterQuery {
  return { from: window.from, to: window.to, status: view.status, user: view.user };
}

export function userQuery(view: UsersView, window: { from: string; to: string }, cursor?: string): UserQuery {
  return { ...userFilterQuery(view, window), sort: view.sort, limit: USERS_PAGE, cursor };
}

/** What the count above the list counts: "users with a failed trace in the last 24 hours". */
export function usersCounted(users: number, view: UsersView, rangeLabel: string): string {
  const which = view.status === "error" ? " with a failed trace" : view.status === "ok" ? " without a failed trace" : "";
  return `${users === 1 ? "user" : "users"}${which} in the last ${rangeLabel}`;
}

/** The sentences under the count: how many had a failure, what they cost, and how uneven that is. */
export function usersSummary(totals: UserTotals, view: UsersView): string {
  if (totals.users === 0) {
    return "";
  }

  const parts: string[] = [];
  if (view.status === undefined) {
    parts.push(
      totals.errorUsers === 0
        ? "None had a failed trace."
        : totals.errorUsers === totals.users
          ? "All of them had a failed trace."
          : `${formatWhole(totals.errorUsers)} had a failed trace (${shareText(totals.errorUsers / totals.users)}).`,
    );
  }

  parts.push(`${formatCost(totals.costUsd / totals.users)} a user, ${formatCost(totals.costUsd)} in all.`);
  if (totals.users >= MIN_USERS_FOR_TOP && totals.costUsd > 0) {
    const share = shareText(totals.topCostUsd / totals.costUsd);
    parts.push(`The costliest ${formatWhole(totals.topUsers)}, a tenth of them, make up ${share} of that.`);
  }

  return parts.join(" ");
}

/** What the list leaves out, or nothing when every trace names a user. */
export function unnamedText({ unnamedTraces }: UserTotals): string | null {
  if (unnamedTraces === 0) {
    return null;
  }

  const rest = unnamedTraces === 1 ? "names no user and is not counted here." : "name no user and are not counted here.";
  return `${plural(unnamedTraces, "trace")} of this window ${rest}`;
}
