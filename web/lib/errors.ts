import type { ErrorGroup, ErrorPoint, ErrorQuery, ErrorSort, ErrorTotals, MetricsInterval, SpanKind } from "@/lib/api/types";
import { formatWhole } from "@/lib/format";
import type { SortOption } from "@/lib/groupView";
import { bucketStarts } from "@/lib/metrics";
import { DEFAULT_RANGE, RANGES, traceIdHref, type TraceRange } from "@/lib/traceFilters";

/** The orders the Errors page offers, the default first (docs/decisions/0055). */
export const ERROR_SORTS: readonly SortOption<ErrorSort>[] = [
  { value: "frequent", label: "Most often" },
  { value: "newest", label: "New first" },
  { value: "recent", label: "Latest activity" },
];

export const ERROR_KINDS: readonly { value: SpanKind; label: string }[] = [
  { value: "llm", label: "Model calls" },
  { value: "tool", label: "Tools" },
  { value: "retrieval", label: "Retrieval" },
  { value: "chain", label: "Steps" },
  { value: "agent", label: "Agents" },
];

export const ERRORS_PAGE = 50;

const MAX_MODEL = 128;
const ERROR_ID = /^[0-9a-f]{32}$/;

/** What the Errors page shows; kept in the address so a view can be shared. */
export interface ErrorsView {
  range: TraceRange;
  sort: ErrorSort;
  kind?: SpanKind;
  model?: string;
  /** One error, instead of the list. */
  error?: string;
}

export const DEFAULT_ERRORS_VIEW: ErrorsView = { range: DEFAULT_RANGE, sort: "frequent" };

/** Reads the view from the page's query string; anything unknown is ignored. */
export function errorsViewFromParams(params: Pick<URLSearchParams, "get">): ErrorsView {
  const model = params.get("model")?.trim().slice(0, MAX_MODEL);
  const error = params.get("error");
  return {
    range: RANGES.find((r) => r.value === params.get("range"))?.value ?? DEFAULT_RANGE,
    sort: (ERROR_SORTS.find((s) => s.value === params.get("sort")) ?? ERROR_SORTS[0]!).value,
    kind: ERROR_KINDS.find((k) => k.value === params.get("kind"))?.value,
    model: model || undefined,
    error: error !== null && ERROR_ID.test(error) ? error : undefined,
  };
}

/** The query string of a view, without defaults, so links stay short. */
export function errorsViewToParams(view: ErrorsView): URLSearchParams {
  const params = new URLSearchParams();
  if (view.range !== DEFAULT_RANGE) {
    params.set("range", view.range);
  }

  if (view.sort !== ERROR_SORTS[0]!.value) {
    params.set("sort", view.sort);
  }

  if (view.kind) {
    params.set("kind", view.kind);
  }

  if (view.model) {
    params.set("model", view.model);
  }

  if (view.error) {
    params.set("error", view.error);
  }

  return params;
}

export function errorsHref(projectId: string, view: Partial<ErrorsView> = {}): string {
  const query = errorsViewToParams({ ...DEFAULT_ERRORS_VIEW, ...view }).toString();
  return `/projects/${encodeURIComponent(projectId)}/errors${query ? `?${query}` : ""}`;
}

export function errorQuery(view: ErrorsView, window: { from: string; to: string }): ErrorQuery {
  return { ...window, kind: view.kind, model: view.model, sort: view.sort, limit: ERRORS_PAGE };
}

/** Link to the step that failed, in its trace. */
export function failureHref(projectId: string, at: { traceId: string; spanId: string; startedAt: string }): string {
  return `${traceIdHref(projectId, at.traceId, at.startedAt)}&span=${encodeURIComponent(at.spanId)}`;
}

/** The range for a link to an error from a trace: a day, or the shortest longer one that reaches back to the trace. */
export function rangeSince(at: string, now: number): TraceRange {
  const age = now - Date.parse(at);
  return RANGES.find((r) => r.ms >= RANGES[1].ms && r.ms > age)?.value ?? RANGES.at(-1)!.value;
}

/** What the count above the list counts: "different errors of gpt-4.1 in the last 24 hours". */
export function errorsCounted(groups: number, view: ErrorsView, rangeLabel: string): string {
  const kind = ERROR_KINDS.find((k) => k.value === view.kind);
  const of = view.model ? ` of ${view.model}` : kind ? ` in ${kind.label.toLowerCase()}` : "";
  return `${groups === 1 ? "error" : "different errors"}${of} in the last ${rangeLabel}`;
}

/** The sentences under the count: how many are new, and what they did. */
export function errorsSummary({ errors, groups, newGroups, traces, users }: ErrorTotals): string {
  if (groups === 0) {
    return "";
  }

  const parts: string[] = [];
  if (newGroups !== null) {
    parts.push(
      groups === 1
        ? newGroups === 1
          ? "It is new."
          : "It is not new."
        : newGroups === 0
          ? "None is new."
          : newGroups === groups
            ? "All of them are new."
            : `${formatWhole(newGroups)} ${newGroups === 1 ? "is" : "are"} new.`,
    );
  }

  const times = errors === 1 ? "once" : `${formatWhole(errors)} times`;
  const where = `${formatWhole(traces)} ${traces === 1 ? "trace" : "traces"}`;
  const whom = users === 0 ? "" : ` of ${formatWhole(users)} ${users === 1 ? "user" : "users"}`;
  parts.push(`${groups === 1 ? "It" : "Together they"} happened ${times}, in ${where}${whom}.`);
  return parts.join(" ");
}

/** The first line of a message, which is the part that names the error. */
export function errorTitle({ message, name }: Pick<ErrorGroup, "message" | "name">): string {
  const line = message?.split(/\r?\n/).find((l) => l.trim() !== "");
  return line?.trim() ?? `${name} failed without a message`;
}

/** Errors for every step of the window; the API lists only the steps that have any. */
export function errorGrid(
  from: string,
  to: string,
  interval: MetricsInterval,
  series: readonly ErrorPoint[],
): { times: number[]; values: number[] } {
  const counts = new Map(series.map((point) => [Date.parse(point.at), point.errors]));
  const times = bucketStarts(from, to, interval);
  return { times, values: times.map((at) => counts.get(at) ?? 0) };
}
