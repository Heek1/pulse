"use client";

import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useMemo, useState } from "react";
import { TimeChart } from "@/components/charts/TimeChart";
import { ErrorTable } from "@/components/errors/ErrorTable";
import { ErrorView } from "@/components/errors/ErrorView";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import filters from "@/components/traces/TraceFilters.module.css";
import { Button } from "@/components/ui/Button";
import { RangePicker, Select } from "@/components/ui/Controls";
import { PageHeader } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import type { ErrorList } from "@/lib/api/types";
import {
  DEFAULT_ERRORS_VIEW,
  ERROR_KINDS,
  ERROR_SORTS,
  errorGrid,
  errorQuery,
  ERRORS_PAGE,
  errorsCounted,
  errorsSummary,
  errorsViewFromParams,
  errorsViewToParams,
  type ErrorsView,
} from "@/lib/errors";
import { formatCount, formatWhole, plural } from "@/lib/format";
import { INTERVAL_LABEL, INTERVAL_MS } from "@/lib/metrics";
import { RANGES, windowFor } from "@/lib/traceFilters";
import { useQuery } from "@/lib/useQuery";
import groups from "../sessions/sessions.module.css";
import styles from "./errors.module.css";

/** The errors last shown, kept on screen while other filters load. */
interface Kept {
  projectId: string;
  data: ErrorList & { at: number };
}

export default function ErrorsPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <Suspense fallback={<Errors projectId={projectId} name={context.project.name} query="" />}>
      <ErrorsFromAddress projectId={projectId} name={context.project.name} />
    </Suspense>
  );
}

function ErrorsFromAddress({ projectId, name }: { projectId: string; name: string }) {
  return <Errors projectId={projectId} name={name} query={useSearchParams().toString()} />;
}

/** The list, or one error when the address names it. */
function Errors({ projectId, name, query }: { projectId: string; name: string; query: string }) {
  const router = useRouter();
  const pathname = usePathname();
  const view = useMemo(() => errorsViewFromParams(new URLSearchParams(query)), [query]);
  const setView = useCallback(
    (next: ErrorsView) => {
      const nextQuery = errorsViewToParams(next).toString();
      router.replace(nextQuery ? `${pathname}?${nextQuery}` : pathname, { scroll: false });
    },
    [pathname, router],
  );

  return view.error ? (
    <ErrorView projectId={projectId} errorId={view.error} view={view} onChange={setView} />
  ) : (
    <List projectId={projectId} name={name} view={view} onChange={setView} />
  );
}

function List({
  projectId,
  name,
  view,
  onChange,
}: {
  projectId: string;
  name: string;
  view: ErrorsView;
  onChange: (view: ErrorsView) => void;
}) {
  const api = useApi();
  const load = useCallback(
    async (signal: AbortSignal) => {
      const at = Date.now();
      return { ...(await api.errors(projectId, errorQuery(view, windowFor(view.range, at)), signal)), at };
    },
    [api, projectId, view],
  );
  const { data, error, loading, refreshing, reload } = useQuery(`errors:${projectId}?${errorsViewToParams(view).toString()}`, load);
  const [kept, setKept] = useState<Kept | null>(null);
  if (data && kept?.data !== data) {
    setKept({ projectId, data });
  }

  const shown = data ?? (kept?.projectId === projectId ? kept.data : undefined);
  const stale = shown !== undefined && data === undefined && error === undefined;
  const rangeIndex = RANGES.findIndex((r) => r.value === view.range);
  const rangeLabel = RANGES[rangeIndex]?.label ?? "24 hours";
  const longer = RANGES[rangeIndex + 1];
  const filtered = view.kind !== undefined || view.model !== undefined;

  return (
    <>
      <PageHeader
        title="Errors"
        description={`What goes wrong in ${name}. Failures that are the same count as one error, at the step where they started.`}
      />
      <div className={filters.bar}>
        <div className={filters.row}>
          <RangePicker value={view.range} onChange={(range) => onChange({ ...view, range })} />
          <Select
            className={filters.grow}
            aria-label="Kind of step"
            value={view.kind ?? ""}
            onChange={(event) => onChange({ ...view, kind: ERROR_KINDS.find((k) => k.value === event.target.value)?.value })}
          >
            <option value="">Any step</option>
            {ERROR_KINDS.map((kind) => (
              <option key={kind.value} value={kind.value}>
                {kind.label}
              </option>
            ))}
          </Select>
          <Select
            className={filters.grow}
            aria-label="Order"
            value={view.sort}
            onChange={(event) => onChange({ ...view, sort: (ERROR_SORTS.find((s) => s.value === event.target.value) ?? ERROR_SORTS[0]!).value })}
          >
            {ERROR_SORTS.map((sort) => (
              <option key={sort.value} value={sort.value}>
                {sort.label}
              </option>
            ))}
          </Select>
          <div className={filters.end}>
            <Button size="sm" onClick={reload} busy={refreshing && !loading}>
              Refresh
            </Button>
          </div>
        </div>
        {view.model && (
          <div className={filters.chips}>
            <span className={filters.chip}>
              <span className={filters.chipLabel}>Model</span>
              <span className={filters.chipValue}>{view.model}</span>
              <button
                type="button"
                className={filters.chipRemove}
                aria-label={`Errors of any model, not only ${view.model}`}
                onClick={() => onChange({ ...view, model: undefined })}
              >
                <svg viewBox="0 0 12 12" aria-hidden="true" focusable="false">
                  <path d="m3 3 6 6m0-6-6 6" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
                </svg>
              </button>
            </span>
          </div>
        )}
      </div>

      {error !== undefined && data === undefined ? (
        <ErrorState error={error} onRetry={reload} />
      ) : shown === undefined ? (
        <SkeletonRows rows={8} label="Loading errors" />
      ) : shown.items.length > 0 ? (
        <>
          {error !== undefined && <Notice tone="error">{errorMessage(error)}</Notice>}
          <div className={styles.top}>
            <div className={groups.summary}>
              <p className={groups.headline}>
                <span className={groups.total}>{formatWhole(shown.totals.groups)}</span>{" "}
                {errorsCounted(shown.totals.groups, view, rangeLabel)}
              </p>
              <p className={groups.lede}>{errorsSummary(shown.totals)}</p>
            </div>
            <OverTime data={shown} stale={stale} />
          </div>
          <ErrorTable projectId={projectId} errors={shown.items} view={view} rangeLabel={rangeLabel} now={shown.at} stale={stale} />
          <div className={groups.footer}>
            <p className={groups.count} aria-live="polite">
              {shown.totals.groups > ERRORS_PAGE ? `The top ${shown.items.length}` : plural(shown.items.length, "error")}
            </p>
            <p className={groups.keys}>
              <kbd>J</kbd> <kbd>K</kbd> move, <kbd>Enter</kbd> opens
            </p>
          </div>
        </>
      ) : filtered ? (
        <EmptyState title="No errors match these filters">
          <p>Nothing of the kind failed in the last {rangeLabel}.</p>
          <div className={groups.emptyActions}>
            {longer && <Button onClick={() => onChange({ ...view, range: longer.value })}>Look at the last {longer.label}</Button>}
            <Button onClick={() => onChange({ ...DEFAULT_ERRORS_VIEW, range: view.range, sort: view.sort })}>Clear filters</Button>
          </div>
        </EmptyState>
      ) : (
        <EmptyState title={`Nothing failed in the last ${rangeLabel}`}>
          <p>
            A step fails when an exception passes through it, or when you call <code>record_error()</code> on it. Every failure shows
            up here, grouped with the others like it.
          </p>
          {longer && (
            <div className={groups.emptyActions}>
              <Button onClick={() => onChange({ ...view, range: longer.value })}>Look at the last {longer.label}</Button>
            </div>
          )}
        </EmptyState>
      )}
    </>
  );
}

function OverTime({ data, stale }: { data: ErrorList; stale: boolean }) {
  const { times, values } = errorGrid(data.from, data.to, data.interval, data.series);
  const per = INTERVAL_LABEL[data.interval];
  return (
    <figure className={styles.chart}>
      <figcaption className={styles.caption}>Failures per {per}</figcaption>
      <TimeChart
        label={`Failures per ${per}`}
        kind="columns"
        times={times}
        step={INTERVAL_MS[data.interval]}
        series={[{ key: "errors", label: "Failures", color: "var(--error)", values }]}
        format={formatCount}
        stale={stale}
        height={150}
      />
    </figure>
  );
}
