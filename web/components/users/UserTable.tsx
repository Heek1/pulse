"use client";

import Link from "next/link";
import { RatingCounts } from "@/components/feedback/Rating";
import styles from "@/components/traces/TraceTable.module.css";
import { Table } from "@/components/ui/Page";
import { Badge } from "@/components/ui/States";
import type { User } from "@/lib/api/types";
import { formatAgo, formatCost, formatCount, formatDateTime } from "@/lib/format";
import { shareText } from "@/lib/groupView";
import { sessionsHref } from "@/lib/sessions";
import { tracesHref } from "@/lib/traceFilters";
import { useRowLinks } from "@/lib/useRowLinks";
import type { UsersView } from "@/lib/users";
import own from "./UserTable.module.css";

interface UserTableProps {
  projectId: string;
  users: User[];
  view: UsersView;
  /** What all the users of the view cost, once it is known. */
  totalUsd: number | undefined;
  /** When the list was read, for "5 min ago". */
  now: number;
  /** The rows belong to the previous filters while new ones load. */
  stale: boolean;
}

function Outcome({ projectId, user, view }: { projectId: string; user: User; view: UsersView }) {
  return (
    <span className={styles.outcome}>
      {user.errorTraces > 0 ? (
        <Link
          href={tracesHref(projectId, { range: view.range, user: user.userRef, status: "error" })}
          className={own.failed}
          title={`Only the failed traces of ${user.userRef}`}
          prefetch={false}
        >
          <Badge tone="error">{formatCount(user.errorTraces)} failed</Badge>
        </Link>
      ) : (
        <Badge tone="live">OK</Badge>
      )}
      {user.ratedUp + user.ratedDown > 0 && <RatingCounts up={user.ratedUp} down={user.ratedDown} />}
    </span>
  );
}

export function UserTable({ projectId, users, view, totalUsd, now, stale }: UserTableProps) {
  const { container, openRow } = useRowLinks();
  const highest = users.reduce((max, user) => Math.max(max, user.costUsd), 0);

  return (
    <div ref={container} className={stale ? styles.stale : undefined} aria-busy={stale || undefined}>
      <Table label="Users" className={styles.table}>
        <thead>
          <tr>
            <th scope="col">User</th>
            <th scope="col" className={styles.wide}>
              Last seen
            </th>
            <th scope="col" className={styles.wide}>
              Status
            </th>
            <th scope="col" className={`${styles.right} ${styles.wide}`}>
              Sessions
            </th>
            <th scope="col" className={styles.right}>
              Traces
            </th>
            <th scope="col" className={`${styles.right} ${styles.wide}`}>
              Tokens
            </th>
            <th scope="col" className={styles.right}>
              Cost
            </th>
            <th scope="col" className={styles.wide}>
              Share of cost
            </th>
          </tr>
        </thead>
        <tbody>
          {users.map((user) => {
            const href = tracesHref(projectId, { range: view.range, user: user.userRef });
            const ago = formatAgo(user.lastSeenAt, now);
            return (
              <tr key={user.userRef} className={styles.row} onClick={(event) => openRow(event, href)}>
                <td className={styles.name}>
                  <Link href={href} className={`${styles.link} ${own.ref}`} title={user.userRef} data-row-link prefetch={false}>
                    {user.userRef}
                  </Link>
                  {/* On a phone the time and the status sit under the ref instead of in columns. */}
                  <span className={`${styles.meta} ${own.meta}`}>
                    <time dateTime={user.lastSeenAt}>{ago}</time>
                    <Outcome projectId={projectId} user={user} view={view} />
                  </span>
                </td>
                <td className={`${styles.when} ${styles.wide}`}>
                  <time dateTime={user.lastSeenAt} title={formatDateTime(user.lastSeenAt)}>
                    {ago}
                  </time>
                </td>
                <td className={styles.wide}>
                  <Outcome projectId={projectId} user={user} view={view} />
                </td>
                <td className={`${styles.right} ${styles.wide} num`}>
                  {user.sessions === 0 ? (
                    <span className="muted">0</span>
                  ) : (
                    <Link
                      href={sessionsHref(projectId, { range: view.range, user: user.userRef })}
                      className={own.count}
                      title={`The sessions of ${user.userRef}`}
                      prefetch={false}
                    >
                      {formatCount(user.sessions)}
                    </Link>
                  )}
                </td>
                <td className={`${styles.right} num`}>{formatCount(user.traces)}</td>
                <td className={`${styles.right} ${styles.wide} num`}>{formatCount(user.inputTokens + user.outputTokens)}</td>
                <td className={`${styles.right} num`}>{formatCost(user.costUsd)}</td>
                <td className={styles.wide}>
                  <span className={own.share}>
                    <span className={own.track} aria-hidden="true">
                      {user.costUsd > 0 && <span className={own.bar} style={{ width: `${(user.costUsd / highest) * 100}%` }} />}
                    </span>
                    <span className={`${styles.right} num`}>{totalUsd ? shareText(user.costUsd / totalUsd) : "–"}</span>
                  </span>
                </td>
              </tr>
            );
          })}
        </tbody>
      </Table>
    </div>
  );
}
