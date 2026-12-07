"use client";

import { usePathname, useRouter, useSearchParams } from "next/navigation";
import { Suspense, useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Heartbeat } from "@/components/heartbeat/Heartbeat";
import { FirstTrace } from "@/components/onboarding/FirstTrace";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { ExportDialog } from "@/components/traces/ExportDialog";
import { TraceFilters } from "@/components/traces/TraceFilters";
import { TraceTable } from "@/components/traces/TraceTable";
import { Button } from "@/components/ui/Button";
import { PageHeader } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, SkeletonRows } from "@/components/ui/States";
import { errorMessage } from "@/lib/api/client";
import { plural } from "@/lib/format";
import {
  filtersFromParams,
  filtersToParams,
  hasNarrowingFilters,
  RANGES,
  rememberListHref,
  windowFor,
  type TraceFilters as Filters,
} from "@/lib/traceFilters";
import { useHotkeys } from "@/lib/useHotkeys";
import { useQuery } from "@/lib/useQuery";
import { useTraceFeed } from "@/lib/useTraceFeed";
import styles from "./traces.module.css";

/** Models seen in the window, for the model filter. */
function useModelOptions(projectId: string | null, range: Filters["range"]): string[] {
  const api = useApi();
  const load = useCallback(
    (signal: AbortSignal) => api.modelMetrics(projectId!, windowFor(range, Date.now()), signal),
    [api, projectId, range],
  );
  const { data } = useQuery(projectId ? `model-options:${projectId}:${range}` : null, load);
  return useMemo(() => [...new Set(data?.models.map((m) => m.model) ?? [])].sort(), [data]);
}

/**
 * The header stays outside the part that reads the filters from the address.
 * The static demo builds this page before any address exists: from the
 * Suspense boundary down it shows the default traces view until the scripts
 * run, while the header is ready in the HTML and never redrawn.
 */
export default function TracesPage() {
  const context = useCurrentProject();
  if (!context) {
    return <NotFoundState what="project" />;
  }

  const projectId = context.project.id;
  return (
    <>
      <PageHeader title="Traces" description={`Requests to ${context.project.name}, newest first.`} />
      <Suspense fallback={<Traces projectId={projectId} query="" />}>
        <TracesFromAddress projectId={projectId} />
      </Suspense>
    </>
  );
}

function TracesFromAddress({ projectId }: { projectId: string }) {
  return <Traces projectId={projectId} query={useSearchParams().toString()} />;
}

function Traces({ projectId, query }: { projectId: string; query: string }) {
  const router = useRouter();
  const pathname = usePathname();
  const filters = useMemo(() => filtersFromParams(new URLSearchParams(query)), [query]);
  const [live, setLive] = useState(true);
  const [exporting, setExporting] = useState(false);
  const feed = useTraceFeed(projectId, filters, live);
  const models = useModelOptions(projectId, filters.range);
  const search = useRef<HTMLInputElement>(null);

  const setFilters = useCallback(
    (next: Filters) => {
      const nextQuery = filtersToParams(next).toString();
      router.replace(nextQuery ? `${pathname}?${nextQuery}` : pathname, { scroll: false });
    },
    [pathname, router],
  );

  useEffect(() => rememberListHref(query ? `${pathname}?${query}` : pathname), [pathname, query]);

  useHotkeys({
    "/": (event) => {
      event.preventDefault();
      search.current?.focus();
    },
  });

  const rangeIndex = RANGES.findIndex((r) => r.value === filters.range);
  const rangeLabel = RANGES[rangeIndex]?.label ?? "24 hours";
  const longer = RANGES[rangeIndex + 1];
  const filtered = hasNarrowingFilters(filters);

  return (
    <>
      <Heartbeat
        projectId={projectId}
        traces={feed.items}
        at={feed.at}
        live={live}
        ready={feed.items.length > 0 || (!feed.loading && feed.error === undefined)}
        stale={feed.stale}
      />
      <TraceFilters
        filters={filters}
        onChange={setFilters}
        models={models}
        live={live}
        onLiveChange={setLive}
        liveFailed={feed.liveFailed}
        streaming={feed.streaming}
        refreshing={feed.refreshing && !feed.loading}
        onRefresh={feed.reload}
        searchRef={search}
      />

      {feed.error !== undefined && feed.items.length === 0 ? (
        <ErrorState error={feed.error} onRetry={feed.reload} />
      ) : feed.loading && !feed.stale ? (
        <SkeletonRows rows={8} label="Loading traces" />
      ) : feed.items.length > 0 ? (
        <>
          {feed.error !== undefined && <Notice tone="error">{errorMessage(feed.error)}</Notice>}
          <TraceTable projectId={projectId} traces={feed.items} now={feed.at} added={feed.added} stale={feed.stale} />
          <div className={styles.footer}>
            <p className={styles.count} aria-live="polite">
              {plural(feed.items.length, "trace")}
              {feed.hasMore ? " so far" : ""}
            </p>
            {feed.hasMore && (
              <Button onClick={feed.loadMore} busy={feed.loadingMore}>
                Load more
              </Button>
            )}
            <Button onClick={() => setExporting(true)}>Export</Button>
            <p className={styles.keys}>
              <kbd>J</kbd> <kbd>K</kbd> move, <kbd>Enter</kbd> opens, <kbd>/</kbd> searches
            </p>
          </div>
          {feed.moreError !== undefined && <Notice tone="error">{errorMessage(feed.moreError)}</Notice>}
          <ExportDialog projectId={projectId} filters={filters} open={exporting} onClose={() => setExporting(false)} />
        </>
      ) : filtered ? (
        <EmptyState title="No traces match these filters">
          <p>Nothing in the last {rangeLabel} matches{longer ? "" : ". Clear a filter to see more"}.</p>
          {longer && (
            <div>
              <Button onClick={() => setFilters({ ...filters, range: longer.value })}>Search the last {longer.label}</Button>
            </div>
          )}
        </EmptyState>
      ) : (
        <EmptyState title={`No traces in the last ${rangeLabel}`}>
          <p>Send one from Python and it shows up here within seconds.</p>
          <FirstTrace settingsHref={`/projects/${projectId}/settings`} />
        </EmptyState>
      )}
    </>
  );
}
