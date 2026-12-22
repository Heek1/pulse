"use client";

import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { useCallback, useMemo, useState, useSyncExternalStore } from "react";
import { FeedbackNote } from "@/components/feedback/Rating";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { ModelList, TraceStatus } from "@/components/traces/Labels";
import { SpanPanel } from "@/components/traces/SpanPanel";
import { Waterfall } from "@/components/traces/Waterfall";
import { Button } from "@/components/ui/Button";
import { CopyButton } from "@/components/ui/Copy";
import { PageHeader } from "@/components/ui/Page";
import { EmptyState, ErrorState, NotFoundState, Notice, Skeleton, SkeletonRows } from "@/components/ui/States";
import { ApiError } from "@/lib/api/client";
import { contentToText, isEmptyContent } from "@/lib/content";
import { evalsBySpan } from "@/lib/evals";
import { formatCost, formatCount, formatDateTime, formatDuration, shortId } from "@/lib/format";
import { sessionHref } from "@/lib/sessions";
import { isSessionHref, listHrefFor, tracesHref } from "@/lib/traceFilters";
import { useHotkeys } from "@/lib/useHotkeys";
import { useQuery } from "@/lib/useQuery";
import { timeline } from "@/lib/waterfall";
import styles from "./TraceView.module.css";

const noSubscription = () => () => {};

/** The list or session the trace was opened from (filters included), read only in the browser. */
function useBackHref(projectId: string): string {
  return useSyncExternalStore(
    noSubscription,
    () => listHrefFor(projectId),
    () => tracesHref(projectId),
  );
}

function TraceSkeleton() {
  return (
    <div className={styles.skeleton} role="status" aria-label="Loading trace">
      <Skeleton width={260} height={34} />
      <Skeleton width="60%" height={18} />
      <SkeletonRows rows={6} label="Loading spans" />
    </div>
  );
}

/**
 * One trace: its summary, context and waterfall, and the selected span's
 * content. The page reads the trace id from its route (or, in the static
 * demo, from `?id=`); `?at=` and `?span=` come from the address.
 */
export function TraceView({ traceId }: { traceId: string }) {
  const api = useApi();
  const router = useRouter();
  const context = useCurrentProject();
  const projectId = context?.project.id ?? null;
  const params = useSearchParams();
  const at = params.get("at") ?? undefined;
  const [selected, setSelected] = useState<string | null>(() => params.get("span"));
  const backHref = useBackHref(projectId ?? "");

  const load = useCallback((signal: AbortSignal) => api.trace(projectId!, traceId, at, signal), [api, projectId, traceId, at]);
  const { data, error, loading, refreshing, reload } = useQuery(projectId ? `trace:${projectId}:${traceId}` : null, load);
  const line = useMemo(() => (data ? timeline(data.trace, data.spans) : null), [data]);
  const checks = useMemo(() => evalsBySpan(data?.evals ?? []), [data]);
  const span = data?.spans.find((s) => s.spanId === selected) ?? null;

  // The selected span lives in the address, so a link can point at one step.
  const select = useCallback((spanId: string | null) => {
    setSelected(spanId);
    const url = new URL(window.location.href);
    if (spanId) {
      url.searchParams.set("span", spanId);
    } else {
      url.searchParams.delete("span");
    }

    window.history.replaceState(window.history.state, "", url);
  }, []);

  useHotkeys({
    Escape: () => (selected !== null ? select(null) : router.push(backHref)),
  });

  if (!context) {
    return <NotFoundState what="project" />;
  }

  const back = (
    <Link href={backHref} className={styles.back}>
      <svg viewBox="0 0 12 12" aria-hidden="true" focusable="false">
        <path d="M7.5 3 4.5 6l3 3" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
      </svg>
      {isSessionHref(backHref) ? "Session" : "Traces"}
    </Link>
  );

  if (loading) {
    return (
      <>
        {back}
        <TraceSkeleton />
      </>
    );
  }

  if (error instanceof ApiError && error.status === 404) {
    return (
      <>
        {back}
        <EmptyState title="This trace is not here">
          <p>It may be older than the project keeps traces, or the link is incomplete.</p>
        </EmptyState>
      </>
    );
  }

  if (!data || !line) {
    return (
      <>
        {back}
        <ErrorState error={error} onRetry={reload} />
      </>
    );
  }

  const { trace, metadata, spans, truncated } = data;
  const tokens = trace.inputTokens + trace.outputTokens;

  return (
    <>
      {back}
      <PageHeader
        title={trace.name ?? "Unnamed trace"}
        description={
          <span className={styles.id}>
            <span className="num" title={trace.traceId}>
              {shortId(trace.traceId, 12)}
            </span>
            <CopyButton text={trace.traceId} label="Copy trace id" />
          </span>
        }
        actions={
          <Button onClick={reload} busy={refreshing}>
            Refresh
          </Button>
        }
      />

      <dl className={styles.stats}>
        <div>
          <dt>Status</dt>
          <dd>
            <TraceStatus status={trace.status} errorCount={trace.errorCount} />
          </dd>
        </div>
        <div className={styles.started}>
          <dt>Started</dt>
          <dd className="num">
            <time dateTime={trace.startedAt}>{formatDateTime(trace.startedAt)}</time>
          </dd>
        </div>
        <div>
          <dt>Duration</dt>
          <dd className="num">{trace.durationMs === null ? "Running" : formatDuration(trace.durationMs)}</dd>
        </div>
        <div>
          <dt>Spans</dt>
          <dd className="num">{formatCount(trace.spanCount)}</dd>
        </div>
        <div>
          <dt>Tokens</dt>
          <dd className="num" title={`${formatCount(trace.inputTokens)} in, ${formatCount(trace.outputTokens)} out`}>
            {formatCount(tokens)}
          </dd>
        </div>
        <div>
          <dt>Cost</dt>
          <dd className="num">{formatCost(trace.costUsd)}</dd>
        </div>
      </dl>

      <dl className={styles.context}>
        <div>
          <dt>Models</dt>
          <dd>
            <ModelList models={trace.models} />
          </dd>
        </div>
        {trace.userRef && (
          <div>
            <dt>User</dt>
            <dd>
              <Link className={styles.ref} href={tracesHref(context.project.id, { user: trace.userRef })}>
                {trace.userRef}
              </Link>
            </dd>
          </div>
        )}
        {trace.sessionRef && (
          <div>
            <dt>Session</dt>
            <dd>
              <Link className={styles.ref} href={sessionHref(context.project.id, trace.sessionRef)}>
                {trace.sessionRef}
              </Link>
            </dd>
          </div>
        )}
        {trace.tags.length > 0 && (
          <div>
            <dt>Tags</dt>
            <dd>
              <ul className={styles.tags}>
                {trace.tags.map((tag) => (
                  <li key={tag}>
                    <Link className={styles.tag} href={tracesHref(context.project.id, { tags: [tag] })}>
                      {tag}
                    </Link>
                  </li>
                ))}
              </ul>
            </dd>
          </div>
        )}
      </dl>

      {trace.feedback !== null && <FeedbackNote feedback={trace.feedback} className={styles.feedback} />}

      {!isEmptyContent(metadata) && (
        <details className={styles.metadata}>
          <summary>Metadata</summary>
          <pre>{contentToText(metadata)}</pre>
        </details>
      )}

      {truncated && <Notice tone="warn">This trace has more than {formatCount(spans.length)} spans; only the first {formatCount(spans.length)} are shown.</Notice>}

      <div className={styles.layout} data-panel={span ? "" : undefined}>
        <Waterfall trace={trace} spans={spans} checks={checks} selectedId={span?.spanId ?? null} onSelect={select} />
        {span && (
          <SpanPanel
            projectId={context.project.id}
            traceId={trace.traceId}
            at={trace.startedAt}
            span={span}
            checks={checks.get(span.spanId) ?? []}
            traceStartMs={line.startMs}
            onClose={() => select(null)}
          />
        )}
      </div>
    </>
  );
}
