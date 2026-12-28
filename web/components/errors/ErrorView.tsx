"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useEffect, useState } from "react";
import { TimeChart } from "@/components/charts/TimeChart";
import { useApi } from "@/components/providers/ApiProvider";
import { KindTag } from "@/components/traces/Labels";
import rows from "@/components/traces/TraceTable.module.css";
import trace from "@/components/traces/TraceView.module.css";
import { Button } from "@/components/ui/Button";
import { RangePicker } from "@/components/ui/Controls";
import { CopyButton } from "@/components/ui/Copy";
import { PageHeader, Section, Table } from "@/components/ui/Page";
import { Badge, EmptyState, ErrorState, Notice, Skeleton, SkeletonRows } from "@/components/ui/States";
import { ApiError, errorMessage } from "@/lib/api/client";
import type { ErrorDetail } from "@/lib/api/types";
import { errorGrid, errorsHref, errorTitle, failureHref, type ErrorsView } from "@/lib/errors";
import { formatAgo, formatCount, formatDateTime, plural } from "@/lib/format";
import { INTERVAL_LABEL, INTERVAL_MS } from "@/lib/metrics";
import { RANGES, rememberListHref, tracesHref, windowFor } from "@/lib/traceFilters";
import { useHotkeys } from "@/lib/useHotkeys";
import { useQuery } from "@/lib/useQuery";
import { useRowLinks } from "@/lib/useRowLinks";
import styles from "./ErrorView.module.css";

type Loaded = ErrorDetail & { at: number };

interface ErrorViewProps {
  projectId: string;
  errorId: string;
  view: ErrorsView;
  onChange: (view: ErrorsView) => void;
}

/** One error: how often it happens, to how many people, and the traces to look into. */
export function ErrorView({ projectId, errorId, view, onChange }: ErrorViewProps) {
  const api = useApi();
  const router = useRouter();
  const backHref = errorsHref(projectId, { ...view, error: undefined });
  const load = useCallback(
    async (signal: AbortSignal): Promise<Loaded> => {
      const at = Date.now();
      return { ...(await api.error(projectId, errorId, windowFor(view.range, at), signal)), at };
    },
    [api, projectId, errorId, view.range],
  );
  const { data, error, loading, refreshing, reload } = useQuery(`error:${projectId}:${errorId}:${view.range}`, load);

  // Another range keeps the page while it loads.
  const [kept, setKept] = useState<Loaded | null>(null);
  if (data && kept !== data) {
    setKept(data);
  }

  const missing = error instanceof ApiError && error.status === 404;
  const shown = data ?? (kept?.error.id === errorId && error === undefined ? kept : undefined);
  const rangeIndex = RANGES.findIndex((r) => r.value === view.range);
  const rangeLabel = RANGES[rangeIndex]?.label ?? "24 hours";
  const longer = RANGES[rangeIndex + 1];

  // A trace opened from here leads back here.
  useEffect(() => rememberListHref(errorsHref(projectId, { ...view, error: errorId })), [projectId, errorId, view]);
  useHotkeys({ Escape: () => router.push(backHref) });

  const back = (
    <Link href={backHref} className={trace.back}>
      <svg viewBox="0 0 12 12" aria-hidden="true" focusable="false">
        <path d="M7.5 3 4.5 6l3 3" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
      </svg>
      Errors
    </Link>
  );

  if (missing) {
    return (
      <>
        {back}
        <EmptyState title={`This error did not happen in the last ${rangeLabel}`}>
          <p>It may be fixed, its traces may be older than the project keeps them, or the link is incomplete.</p>
          {longer && (
            <div className={styles.actions}>
              <Button onClick={() => onChange({ ...view, range: longer.value })}>Look at the last {longer.label}</Button>
            </div>
          )}
        </EmptyState>
      </>
    );
  }

  if (shown === undefined) {
    return (
      <>
        {back}
        {loading ? (
          <div className={trace.skeleton} role="status" aria-label="Loading error">
            <Skeleton width={420} height={34} />
            <Skeleton height={76} />
            <Skeleton height={200} />
            <SkeletonRows rows={5} label="Loading traces" />
          </div>
        ) : (
          <ErrorState error={error} onRetry={reload} />
        )}
      </>
    );
  }

  const group = shown.error;
  const title = errorTitle(group);
  const { times, values } = errorGrid(shown.from, shown.to, shown.interval, shown.series);
  const per = INTERVAL_LABEL[shown.interval];
  const stale = data === undefined;

  return (
    <>
      {back}
      <PageHeader
        title={<span className={styles.title}>{title}</span>}
        description={
          <span className={trace.id}>
            <KindTag kind={group.kind} />
            <span>{group.name}</span>
            {group.isNew && <Badge tone="warn">New</Badge>}
            <CopyButton text={group.message ?? title} label="Copy message" />
          </span>
        }
        actions={
          <>
            <RangePicker value={view.range} onChange={(range) => onChange({ ...view, range })} />
            <Button onClick={reload} busy={refreshing || stale}>
              Refresh
            </Button>
          </>
        }
      />
      {error !== undefined && <Notice tone="error">{errorMessage(error)}</Notice>}
      {group.message !== null && group.message.trim() !== title && <pre className={styles.message}>{group.message}</pre>}

      <div className={stale ? rows.stale : undefined} aria-busy={stale || undefined}>
        <dl className={trace.stats}>
          <div>
            <dt>Times</dt>
            <dd className="num">{formatCount(group.errors)}</dd>
          </div>
          <div>
            <dt>Traces</dt>
            <dd className="num">{formatCount(group.traces)}</dd>
          </div>
          <div>
            <dt>Users</dt>
            <dd className="num">{formatCount(group.users)}</dd>
          </div>
          <div>
            <dt>First seen</dt>
            <dd>
              <time dateTime={group.firstSeenAt} title={formatDateTime(group.firstSeenAt)}>
                {formatAgo(group.firstSeenAt, shown.at)}
              </time>
            </dd>
          </div>
          <div>
            <dt>Last seen</dt>
            <dd>
              <time dateTime={group.lastSeenAt} title={formatDateTime(group.lastSeenAt)}>
                {formatAgo(group.lastSeenAt, shown.at)}
              </time>
            </dd>
          </div>
          {group.models.length > 0 && (
            <div className={styles.models}>
              <dt>{group.models.length === 1 ? "Model" : "Models"}</dt>
              <dd>{group.models.join(", ")}</dd>
            </div>
          )}
        </dl>

        <Section title="Over time" description={`Failures per ${per}, in the last ${rangeLabel}.`} labelledBy="error-time">
          <TimeChart
            label={`Failures per ${per}`}
            kind="columns"
            times={times}
            step={INTERVAL_MS[shown.interval]}
            series={[{ key: "errors", label: "Failures", color: "var(--error)", values }]}
            format={formatCount}
            stale={stale}
          />
        </Section>

        <Section
          title="Where it happened"
          description={
            shown.occurrences.length < group.errors
              ? `The latest ${shown.occurrences.length}. Each opens its trace at the step that failed.`
              : "Each opens its trace at the step that failed."
          }
          labelledBy="error-traces"
        >
          <Occurrences projectId={projectId} data={shown} view={view} />
        </Section>
      </div>
      <p className="visually-hidden" aria-live="polite">
        {plural(group.errors, "failure")} in the last {rangeLabel}
      </p>
    </>
  );
}

function Occurrences({ projectId, data, view }: { projectId: string; data: Loaded; view: ErrorsView }) {
  const { container, openRow } = useRowLinks();
  const llm = data.error.kind === "llm";
  // The messages of one error can differ in an id or an amount; only then are they worth a column.
  const varies = data.occurrences.some((o) => o.message !== data.error.message);
  return (
    <div ref={container}>
      <Table label="Traces with this error" className={rows.table}>
        <thead>
          <tr>
            <th scope="col">Trace</th>
            {varies && (
              <th scope="col" className={rows.wide}>
                Message
              </th>
            )}
            {llm && (
              <th scope="col" className={rows.wide}>
                Model
              </th>
            )}
            <th scope="col">User</th>
            <th scope="col" className={rows.right}>
              When
            </th>
          </tr>
        </thead>
        <tbody>
          {data.occurrences.map((o) => {
            const href = failureHref(projectId, o);
            return (
              <tr key={`${o.traceId}-${o.spanId}`} className={rows.row} onClick={(event) => openRow(event, href)}>
                <td className={rows.name}>
                  <Link href={href} className={rows.link} data-row-link prefetch={false}>
                    {o.traceName ?? "Unnamed trace"}
                  </Link>
                </td>
                {varies && (
                  <td className={`${styles.said} ${rows.wide}`} title={o.message ?? undefined}>
                    {o.message ?? <span className="muted">No message</span>}
                  </td>
                )}
                {llm && <td className={rows.wide}>{o.model ?? <span className="muted">Not named</span>}</td>}
                <td className={styles.user}>
                  {o.userRef === null ? (
                    <span className="muted">Not named</span>
                  ) : (
                    <Link
                      href={tracesHref(projectId, { range: view.range, user: o.userRef, status: "error" })}
                      title={`The failed traces of ${o.userRef}`}
                      prefetch={false}
                    >
                      {o.userRef}
                    </Link>
                  )}
                </td>
                <td className={`${rows.when} ${rows.right}`}>
                  <time dateTime={o.startedAt} title={formatDateTime(o.startedAt)}>
                    {formatAgo(o.startedAt, data.at)}
                  </time>
                </td>
              </tr>
            );
          })}
        </tbody>
      </Table>
    </div>
  );
}
