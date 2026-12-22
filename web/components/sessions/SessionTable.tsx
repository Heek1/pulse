"use client";

import Link from "next/link";
import { RatingCounts } from "@/components/feedback/Rating";
import styles from "@/components/traces/TraceTable.module.css";
import { Table } from "@/components/ui/Page";
import { Badge } from "@/components/ui/States";
import type { Session } from "@/lib/api/types";
import { formatAgo, formatCost, formatCount, formatDateTime, formatDuration } from "@/lib/format";
import { sessionHref, sessionsHref, type SessionsView } from "@/lib/sessions";
import { useRowLinks } from "@/lib/useRowLinks";
import own from "./SessionTable.module.css";

interface SessionTableProps {
  projectId: string;
  sessions: Session[];
  view: SessionsView;
  /** When the list was read, for "5 min ago". */
  now: number;
  /** The rows belong to the previous filters while new ones load. */
  stale: boolean;
}

function Outcome({ session }: { session: Session }) {
  return (
    <span className={styles.outcome}>
      {session.errorTraces > 0 ? <Badge tone="error">{formatCount(session.errorTraces)} failed</Badge> : <Badge tone="live">OK</Badge>}
      {session.ratedUp + session.ratedDown > 0 && <RatingCounts up={session.ratedUp} down={session.ratedDown} />}
    </span>
  );
}

export function SessionTable({ projectId, sessions, view, now, stale }: SessionTableProps) {
  const { container, openRow } = useRowLinks();

  return (
    <div ref={container} className={stale ? styles.stale : undefined} aria-busy={stale || undefined}>
      <Table label="Sessions" className={styles.table}>
        <thead>
          <tr>
            <th scope="col">Session</th>
            <th scope="col" className={styles.wide}>
              User
            </th>
            <th scope="col" className={styles.wide}>
              Last activity
            </th>
            <th scope="col" className={`${styles.right} ${styles.wide}`}>
              Length
            </th>
            <th scope="col" className={styles.right}>
              Traces
            </th>
            <th scope="col" className={styles.wide}>
              Status
            </th>
            <th scope="col" className={`${styles.right} ${styles.wide}`}>
              Tokens
            </th>
            <th scope="col" className={styles.right}>
              Cost
            </th>
          </tr>
        </thead>
        <tbody>
          {sessions.map((session) => {
            const href = sessionHref(projectId, session.sessionRef, view);
            const ago = formatAgo(session.endedAt, now);
            return (
              <tr key={session.sessionRef} className={styles.row} onClick={(event) => openRow(event, href)}>
                <td className={styles.name}>
                  <Link href={href} className={`${styles.link} ${own.ref}`} title={session.sessionRef} data-row-link prefetch={false}>
                    {session.sessionRef}
                  </Link>
                  {/* On a phone the time and the status sit under the ref instead of in columns. */}
                  <span className={styles.meta}>
                    <time dateTime={session.endedAt}>{ago}</time>
                    <Outcome session={session} />
                  </span>
                </td>
                <td className={`${styles.wide} ${own.user}`}>
                  {session.userRef === null ? (
                    <span className="muted">None</span>
                  ) : view.user === session.userRef ? (
                    <span className={own.ref}>{session.userRef}</span>
                  ) : (
                    <Link
                      href={sessionsHref(projectId, { ...view, user: session.userRef })}
                      className={own.filter}
                      title={`Only the sessions of ${session.userRef}`}
                      prefetch={false}
                    >
                      {session.userRef}
                    </Link>
                  )}
                </td>
                <td className={`${styles.when} ${styles.wide}`}>
                  <time dateTime={session.endedAt} title={formatDateTime(session.endedAt)}>
                    {ago}
                  </time>
                </td>
                <td className={`${styles.right} ${styles.wide} num`}>{formatDuration(session.durationMs)}</td>
                <td className={`${styles.right} num`}>{formatCount(session.traces)}</td>
                <td className={styles.wide}>
                  <Outcome session={session} />
                </td>
                <td className={`${styles.right} ${styles.wide} num`}>{formatCount(session.inputTokens + session.outputTokens)}</td>
                <td className={`${styles.right} num`}>{formatCost(session.costUsd)}</td>
              </tr>
            );
          })}
        </tbody>
      </Table>
    </div>
  );
}
