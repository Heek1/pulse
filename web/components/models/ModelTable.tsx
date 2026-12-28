import Link from "next/link";
import { Table } from "@/components/ui/Page";
import type { CallStats, ModelSeries } from "@/lib/api/types";
import { errorsHref } from "@/lib/errors";
import { formatCost, formatCount, formatDuration } from "@/lib/format";
import { errorRate, formatPercent, niceTicks } from "@/lib/metrics";
import { modelColor } from "@/lib/modelColor";
import { tracesHref, type TraceRange } from "@/lib/traceFilters";
import styles from "./ModelTable.module.css";

interface ModelTableProps {
  projectId: string;
  models: readonly ModelSeries[];
  /** Totals of every model, for each model's share of the cost. */
  totals: CallStats;
  range: TraceRange;
  stale?: boolean;
}

const RANGE_WIDTH = 120;
const SHARE_WIDTH = 64;

/** p50 to p95 on a scale shared by every row, so rows compare at a glance. */
function LatencyRange({ p50, p95, top, color }: { p50: number; p95: number; top: number; color: string }) {
  const x = (ms: number) => 4 + (Math.min(ms, top) / top) * (RANGE_WIDTH - 8);
  return (
    <svg className={styles.range} width={RANGE_WIDTH} height={12} viewBox={`0 0 ${RANGE_WIDTH} 12`} aria-hidden="true">
      <line className={styles.track} x1={4} x2={RANGE_WIDTH - 4} y1={6} y2={6} />
      <line x1={x(p50)} x2={x(p95)} y1={6} y2={6} style={{ stroke: color }} strokeWidth={2} strokeLinecap="round" />
      <circle className={styles.end} cx={x(p50)} cy={6} r={3.5} style={{ fill: color }} />
      <circle className={styles.end} cx={x(p95)} cy={6} r={3.5} style={{ fill: color }} />
    </svg>
  );
}

/**
 * Every model of the window, costliest first: calls, errors, tokens, its share
 * of the cost, its latency and how fast its streamed answers start. A model's
 * name opens its traces, and its error count what went wrong.
 */
export function ModelTable({ projectId, models, totals, range, stale = false }: ModelTableProps) {
  // A project that never streams has no first tokens to compare.
  const streams = (totals.streamedCalls ?? 0) > 0;
  const latencyTop = niceTicks(Math.max(0, ...models.map((m) => m.totals.p95Ms ?? 0))).at(-1)!;

  return (
    <div className={stale ? `${styles.wrap} ${styles.stale}` : styles.wrap}>
      <Table label="Models">
        <thead>
          <tr>
            <th scope="col">Model</th>
            <th scope="col" className={styles.right}>
              Calls
            </th>
            <th scope="col" className={styles.right}>
              Errors
            </th>
            <th scope="col" className={styles.right}>
              Tokens in / out
            </th>
            <th scope="col">Cost</th>
            <th scope="col">Latency, median to p95</th>
            {streams && (
              <th scope="col" className={styles.right}>
                First token, median
              </th>
            )}
          </tr>
        </thead>
        <tbody>
          {models.map((m) => {
            const color = modelColor(m.model);
            const share = totals.costUsd > 0 ? m.totals.costUsd / totals.costUsd : 0;
            const { p50Ms, p95Ms } = m.totals;
            return (
              <tr key={`${m.provider}/${m.model}`}>
                <th scope="row" className={styles.modelCell}>
                  <Link className={styles.model} href={tracesHref(projectId, { range, model: m.model })}>
                    <span className={styles.swatch} style={{ background: color }} aria-hidden="true" />
                    <span className={styles.name}>{m.model}</span>
                  </Link>
                  <span className={styles.provider}>{m.provider}</span>
                </th>
                <td className={`num ${styles.right}`}>{formatCount(m.totals.calls)}</td>
                <td className={`num ${styles.right}`}>
                  {m.totals.errors > 0 ? (
                    <span className={styles.errors}>
                      <span className={styles.errorDot} aria-hidden="true" />
                      <Link
                        className={styles.errorCount}
                        href={errorsHref(projectId, { range, model: m.model })}
                        title={`The errors of ${m.model}`}
                        prefetch={false}
                      >
                        {formatCount(m.totals.errors)}
                      </Link>
                      <span className="muted"> ({formatPercent(errorRate(m.totals))})</span>
                    </span>
                  ) : (
                    <span className="muted">0</span>
                  )}
                </td>
                <td className={`num ${styles.right}`}>
                  {formatCount(m.totals.inputTokens)} <span className="muted">/</span> {formatCount(m.totals.outputTokens)}
                </td>
                <td>
                  <span className={styles.cost}>
                    <span className={`num ${styles.costValue}`}>{formatCost(m.totals.costUsd)}</span>
                    <span className={styles.share} style={{ width: SHARE_WIDTH }} aria-hidden="true">
                      <span style={{ width: `${Math.max(share > 0 ? 3 : 0, share * 100)}%`, background: color }} />
                    </span>
                    <span className={`num muted ${styles.shareText}`}>{formatPercent(share)}</span>
                  </span>
                </td>
                <td>
                  {p50Ms !== null && p95Ms !== null ? (
                    <span className={styles.latency}>
                      <LatencyRange p50={p50Ms} p95={p95Ms} top={latencyTop} color={color} />
                      <span className="num">
                        {formatDuration(p50Ms)} <span className="muted">to</span> {formatDuration(p95Ms)}
                      </span>
                    </span>
                  ) : (
                    <span className="muted">Not measured</span>
                  )}
                </td>
                {streams && (
                  <td className={`num ${styles.right}`}>
                    {typeof m.totals.firstTokenP50Ms === "number" ? (
                      formatDuration(m.totals.firstTokenP50Ms)
                    ) : (
                      <span className="muted">Not streamed</span>
                    )}
                  </td>
                )}
              </tr>
            );
          })}
        </tbody>
      </Table>
    </div>
  );
}
