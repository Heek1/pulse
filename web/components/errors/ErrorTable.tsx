"use client";

import Link from "next/link";
import { KindTag } from "@/components/traces/Labels";
import rows from "@/components/traces/TraceTable.module.css";
import { Table } from "@/components/ui/Page";
import { Badge } from "@/components/ui/States";
import type { ErrorGroup } from "@/lib/api/types";
import { errorsHref, errorTitle, type ErrorsView } from "@/lib/errors";
import { formatAgo, formatCount, formatDateTime, plural } from "@/lib/format";
import { useRowLinks } from "@/lib/useRowLinks";
import styles from "./ErrorTable.module.css";

const BAR = 4;
const GAP = 1;
const HEIGHT = 24;

/** How an error's failures spread over the window, on a scale of its own: a burst, a drip, or over. */
export function Trend({ counts }: { counts: readonly number[] }) {
  const highest = Math.max(1, ...counts);
  const width = counts.length * (BAR + GAP) - GAP;
  return (
    <svg className={styles.trend} width={width} height={HEIGHT} viewBox={`0 0 ${width} ${HEIGHT}`} aria-hidden="true">
      {counts.map((count, i) => {
        const height = count === 0 ? 1 : Math.max(3, Math.round((count / highest) * HEIGHT));
        return (
          <rect
            key={i}
            className={count === 0 ? styles.none : styles.bar}
            x={i * (BAR + GAP)}
            y={HEIGHT - height}
            width={BAR}
            height={height}
          />
        );
      })}
    </svg>
  );
}

interface ErrorTableProps {
  projectId: string;
  errors: ErrorGroup[];
  view: ErrorsView;
  rangeLabel: string;
  /** When the list was read, for "5 min ago". */
  now: number;
  /** The rows belong to the previous filters while new ones load. */
  stale: boolean;
}

/** The different errors of the window; a row opens the traces it happened in. */
export function ErrorTable({ projectId, errors, view, rangeLabel, now, stale }: ErrorTableProps) {
  const { container, openRow } = useRowLinks();
  return (
    <div ref={container} className={stale ? rows.stale : undefined} aria-busy={stale || undefined}>
      <Table label="Errors" className={rows.table}>
        <thead>
          <tr>
            <th scope="col">Error</th>
            <th scope="col" className={rows.wide}>
              Last {rangeLabel}
            </th>
            <th scope="col" className={rows.right}>
              Times
            </th>
            <th scope="col" className={`${rows.right} ${rows.wide}`}>
              Users
            </th>
            <th scope="col" className={rows.wide}>
              First seen
            </th>
            <th scope="col" className={rows.wide}>
              Last seen
            </th>
          </tr>
        </thead>
        <tbody>
          {errors.map((error) => {
            const href = errorsHref(projectId, { ...view, error: error.id });
            return (
              <tr key={error.id} className={rows.row} onClick={(event) => openRow(event, href)}>
                <td className={styles.error}>
                  <span className={styles.head}>
                    <Link href={href} className={styles.title} title={error.message ?? undefined} data-row-link prefetch={false}>
                      {errorTitle(error)}
                    </Link>
                    {error.isNew && <Badge tone="warn">New</Badge>}
                  </span>
                  <span className={styles.where}>
                    <KindTag kind={error.kind} />
                    <span className={styles.step}>{error.name}</span>
                    {error.models.length > 0 && <span className={styles.models}>{error.models.join(", ")}</span>}
                    {/* On a phone the last column sits here instead. */}
                    <time dateTime={error.lastSeenAt} className={styles.ago}>
                      {formatAgo(error.lastSeenAt, now)}
                    </time>
                  </span>
                </td>
                <td className={rows.wide}>
                  <Trend counts={error.trend} />
                </td>
                <td className={`${rows.right} num`} title={`In ${plural(error.traces, "trace")}`}>
                  {formatCount(error.errors)}
                </td>
                <td className={`${rows.right} ${rows.wide} num`}>
                  {error.users === 0 ? <span className="muted">0</span> : formatCount(error.users)}
                </td>
                <td className={`${rows.when} ${rows.wide}`}>
                  <time dateTime={error.firstSeenAt} title={formatDateTime(error.firstSeenAt)}>
                    {formatAgo(error.firstSeenAt, now)}
                  </time>
                </td>
                <td className={`${rows.when} ${rows.wide}`}>
                  <time dateTime={error.lastSeenAt} title={formatDateTime(error.lastSeenAt)}>
                    {formatAgo(error.lastSeenAt, now)}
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
