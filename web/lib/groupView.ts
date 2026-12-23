import type { SpanStatus } from "@/lib/api/types";
import { DEFAULT_RANGE, RANGES, type TraceRange } from "@/lib/traceFilters";

/** The longest user or session ref the API accepts. */
export const MAX_REF = 256;

/** An order a list offers; the first of a list is its default. */
export interface SortOption<S extends string> {
  value: S;
  label: string;
}

/** What a list of grouped traces, by session or by user, shows of a project. */
export interface GroupView<S extends string> {
  range: TraceRange;
  sort: S;
  status?: SpanStatus;
  user?: string;
}

/** Reads a list's view from the page's query string; anything unknown is ignored. */
export function groupViewFromParams<S extends string>(
  params: Pick<URLSearchParams, "get">,
  sorts: readonly SortOption<S>[],
): GroupView<S> {
  const status = params.get("status");
  const user = params.get("user")?.trim().slice(0, MAX_REF);
  return {
    range: RANGES.find((r) => r.value === params.get("range"))?.value ?? DEFAULT_RANGE,
    sort: (sorts.find((s) => s.value === params.get("sort")) ?? sorts[0]!).value,
    status: status === "ok" || status === "error" ? status : undefined,
    user: user || undefined,
  };
}

/** The query string of a view, without defaults, so links stay short. */
export function groupViewToParams<S extends string>(view: GroupView<S>, sorts: readonly SortOption<S>[]): URLSearchParams {
  const params = new URLSearchParams();
  if (view.range !== DEFAULT_RANGE) {
    params.set("range", view.range);
  }

  if (view.sort !== sorts[0]!.value) {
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

/** A part of a whole in words: "<0.1%", "2.9%", "48%". */
export function shareText(value: number): string {
  const percent = value * 100;
  return percent > 0 && percent < 0.1 ? "<0.1%" : `${percent.toFixed(percent < 10 ? 1 : 0)}%`;
}
