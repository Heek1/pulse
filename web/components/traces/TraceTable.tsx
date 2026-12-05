"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useRef, type MouseEvent } from "react";
import { Table } from "@/components/ui/Page";
import type { Trace } from "@/lib/api/types";
import { formatAgo, formatCost, formatCount, formatDateTime, formatDuration } from "@/lib/format";
import { withBasePath } from "@/lib/demo/mode";
import { traceHref } from "@/lib/traceFilters";
import { useHotkeys } from "@/lib/useHotkeys";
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

/** Moves focus to the next or previous row's link; from outside the table, to the first row. */
function moveFocus(container: HTMLElement | null, step: 1 | -1) {
  const links = [...(container?.querySelectorAll<HTMLAnchorElement>("a[data-row-link]") ?? [])];
  if (links.length === 0) {
    return;
  }

  const index = links.findIndex((link) => link === document.activeElement);
  const next = index === -1 ? (step === 1 ? 0 : links.length - 1) : Math.min(Math.max(index + step, 0), links.length - 1);
  links[next]?.focus();
  links[next]?.closest("tr")?.scrollIntoView({ block: "nearest" });
}

export function TraceTable({ projectId, traces, now, added, stale }: TraceTableProps) {
  const router = useRouter();
  const container = useRef<HTMLDivElement>(null);

  useHotkeys({
    j: (event) => {
      event.preventDefault();
      moveFocus(container.current, 1);
    },
    k: (event) => {
      event.preventDefault();
      moveFocus(container.current, -1);
    },
  });

  // The whole row opens the trace; the link in it stays the accessible way there.
  function openRow(event: MouseEvent<HTMLTableRowElement>, href: string) {
    const target = event.target as HTMLElement;
    if (target.closest("a, button") || window.getSelection()?.toString()) {
      return;
    }

    if (event.metaKey || event.ctrlKey) {
      window.open(withBasePath(href), "_blank", "noopener");
    } else {
      router.push(href);
    }
  }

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
            const status = <TraceStatus status={trace.status} errorCount={trace.errorCount} />;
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
