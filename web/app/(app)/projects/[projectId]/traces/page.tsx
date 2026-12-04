"use client";

import { useCallback } from "react";
import { FirstTrace } from "@/components/onboarding/FirstTrace";
import { useApi } from "@/components/providers/ApiProvider";
import { useCurrentProject } from "@/components/providers/MeProvider";
import { Button } from "@/components/ui/Button";
import { PageHeader, Table } from "@/components/ui/Page";
import { Badge, EmptyState, ErrorState, NotFoundState, SkeletonRows } from "@/components/ui/States";
import type { Trace } from "@/lib/api/types";
import { formatAgo, formatCost, formatCount, formatDateTime, formatDuration } from "@/lib/format";
import { modelColor } from "@/lib/modelColor";
import { useQuery } from "@/lib/useQuery";
import styles from "./traces.module.css";

function Models({ models }: { models: string[] }) {
  if (models.length === 0) {
    return <span className="muted">None</span>;
  }

  return (
    <ul className={styles.models}>
      {models.map((model) => (
        <li key={model} className={styles.model}>
          <span className={styles.swatch} style={{ background: modelColor(model) }} aria-hidden="true" />
          {model}
        </li>
      ))}
    </ul>
  );
}

function TraceTable({ traces, now }: { traces: Trace[]; now: number }) {
  return (
    <Table label="Traces">
      <thead>
        <tr>
          <th scope="col">Started</th>
          <th scope="col">Name</th>
          <th scope="col">Status</th>
          <th scope="col" className={styles.right}>
            Duration
          </th>
          <th scope="col" className={styles.right}>
            Spans
          </th>
          <th scope="col" className={styles.right}>
            Tokens
          </th>
          <th scope="col" className={styles.right}>
            Cost
          </th>
          <th scope="col">Models</th>
        </tr>
      </thead>
      <tbody>
        {traces.map((trace) => (
          <tr key={trace.traceId}>
            <td>
              <time dateTime={trace.startedAt} title={formatDateTime(trace.startedAt)}>
                {formatAgo(trace.startedAt, now)}
              </time>
            </td>
            <td className={styles.name}>{trace.name ?? <span className="muted">Unnamed</span>}</td>
            <td>
              {trace.status === "error" ? (
                <Badge tone="error">{trace.errorCount === 1 ? "1 error" : `${trace.errorCount} errors`}</Badge>
              ) : (
                <Badge tone="live">OK</Badge>
              )}
            </td>
            <td className={`${styles.right} num`}>{trace.durationMs === null ? "Running" : formatDuration(trace.durationMs)}</td>
            <td className={`${styles.right} num`}>{formatCount(trace.spanCount)}</td>
            <td className={`${styles.right} num`}>{formatCount(trace.inputTokens + trace.outputTokens)}</td>
            <td className={`${styles.right} num`}>{formatCost(trace.costUsd)}</td>
            <td>
              <Models models={trace.models} />
            </td>
          </tr>
        ))}
      </tbody>
    </Table>
  );
}

export default function TracesPage() {
  const api = useApi();
  const context = useCurrentProject();
  const projectId = context?.project.id;
  const load = useCallback(
    // The time of the answer, so "2 min ago" is measured from when the list was read.
    async (signal: AbortSignal) => ({ list: await api.traces(projectId!, { limit: 50 }, signal), at: Date.now() }),
    [api, projectId],
  );
  const { data, error, loading, refreshing, reload } = useQuery(projectId ? `traces:${projectId}` : null, load);

  if (!context) {
    return <NotFoundState what="project" />;
  }

  return (
    <>
      <PageHeader
        title="Traces"
        description={`Requests to ${context.project.name} in the last 24 hours, newest first.`}
        actions={
          <Button onClick={reload} busy={refreshing && !loading}>
            Refresh
          </Button>
        }
      />
      {loading ? (
        <SkeletonRows rows={8} label="Loading traces" />
      ) : error && !data ? (
        <ErrorState error={error} onRetry={reload} />
      ) : data && data.list.items.length > 0 ? (
        <TraceTable traces={data.list.items} now={data.at} />
      ) : (
        <EmptyState title="No traces in the last 24 hours">
          <p>Send one from Python and it shows up here within seconds.</p>
          <FirstTrace settingsHref={`/projects/${context.project.id}/settings`} />
        </EmptyState>
      )}
    </>
  );
}
