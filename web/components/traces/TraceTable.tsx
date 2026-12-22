"use client";

import Link from "next/link";
import { RatingMark } from "@/components/feedback/Rating";
import { Table } from "@/components/ui/Page";
import type { Trace } from "@/lib/api/types";
import { formatAgo, formatCost, formatCount, formatDateTime, formatDuration } from "@/lib/format";
import { traceHref } from "@/lib/traceFilters";
import { useRowLinks } from "@/lib/useRowLinks";
import { ModelList, TraceStatus } from "./Labels";
import styles from "./TraceTable.module.css";

interface TraceTableProps {
  projectId: string;
  traces: Trace[];
  /** When the list was read, for "5 s ago". */
  now: number;
  /** Traces that just arrived in live mode. */
  added: ReadonlySet<string>;
  /** The rows belong to the previous filters while new ones load. */
  stale: boolean;
}

export function TraceTable({ projectId, traces, now, added, stale }: TraceTableProps) {
  const { container, openRow } = useRowLinks();

  return (
    <div ref={container} className={stale ? styles.stale : undefined} aria-busy={stale || undefined}>
      <Table label="Traces" className={styles.table}>
        <thead>
          <tr>
            <th scope="col" className={styles.wide}>
              Started
            </th>
            <th scope="col">Name</th>
            <th scope="col" className={styles.wide}>
              Status
            </th>
            <th scope="col" className={styles.right}>
              Duration
            </th>
            <th scope="col" className={`${styles.right} ${styles.wide}`}>
              Spans
            </th>
            <th scope="col" className={`${styles.right} ${styles.wide}`}>
              Tokens
            </th>
            <th scope="col" className={styles.right}>
              Cost
            </th>
            <th scope="col" className={styles.wide}>
              Models
            </th>
          </tr>
        </thead>
        <tbody>
          {traces.map((trace) => {
            const href = traceHref(projectId, trace);
            const ago = formatAgo(trace.startedAt, now);
            const status = (
              <span className={styles.outcome}>
                <TraceStatus status={trace.status} errorCount={trace.errorCount} />
                {trace.feedback !== null && <RatingMark feedback={trace.feedback} />}
              </span>
            );
            return (
              <tr
                key={trace.traceId}
                className={styles.row}
                data-fresh={added.has(trace.traceId) || undefined}
                onClick={(event) => openRow(event, href)}
              >
                <td className={`${styles.when} ${styles.wide}`}>
                  <time dateTime={trace.startedAt} title={formatDateTime(trace.startedAt)}>
                    {ago}
                  </time>
                </td>
                <td className={styles.name}>
                  <Link href={href} className={styles.link} data-row-link prefetch={false}>
                    {trace.name ?? <span className="muted">Unnamed</span>}
                  </Link>
                  {/* On a phone the start and the status sit under the name instead of in columns. */}
                  <span className={styles.meta}>
                    <time dateTime={trace.startedAt}>{ago}</time>
                    {status}
                  </span>
                </td>
                <td className={styles.wide}>{status}</td>
                <td className={`${styles.right} num`}>
                  {trace.durationMs === null ? <span className="muted">Running</span> : formatDuration(trace.durationMs)}
                </td>
                <td className={`${styles.right} ${styles.wide} num`}>{formatCount(trace.spanCount)}</td>
                <td className={`${styles.right} ${styles.wide} num`}>{formatCount(trace.inputTokens + trace.outputTokens)}</td>
                <td className={`${styles.right} num`}>{formatCost(trace.costUsd)}</td>
                <td className={styles.wide}>
                  <ModelList models={trace.models} />
                </td>
              </tr>
            );
          })}
        </tbody>
      </Table>
    </div>
  );
}
