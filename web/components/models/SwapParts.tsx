import Link from "next/link";
import type { ReactNode } from "react";
import { Table } from "@/components/ui/Page";
import type { LatencyEstimate, ModelSwap, SwapTotals } from "@/lib/api/types";
import { formatCost, formatCount, formatDuration } from "@/lib/format";
import { formatPercent } from "@/lib/metrics";
import { difference, formatDifference, formatPrice, formatShare } from "@/lib/modelSwap";
import { modelColor } from "@/lib/modelColor";
import styles from "./SwapParts.module.css";

/** Dots in a row of the headline; each is 2 % of the larger cost. */
const DOTS = 50;

type Tone = "save" | "more" | "same";

function toneOf(totals: Pick<SwapTotals, "recordedCostUsd" | "simulatedCostUsd">): Tone {
  const { usd } = difference(totals);
  return Math.abs(usd) < 0.00005 ? "same" : usd < 0 ? "save" : "more";
}

/** A row of dots, lit in proportion to the cost: the dashboard's dot matrix, as a bar. */
function DotRow({ value, max, lit }: { value: number; max: number; lit: string | undefined }) {
  const count = max > 0 ? Math.max(value > 0 ? 1 : 0, Math.round((value / max) * DOTS)) : 0;
  return (
    <span className={styles.dots} aria-hidden="true">
      {Array.from({ length: DOTS }, (_, i) => (
        <span key={i} className={[styles.dot, i < count ? lit : ""].filter(Boolean).join(" ")} />
      ))}
    </span>
  );
}

/** Words for a share, without its sign: "74%". */
const share = (value: number) => formatShare(value).replace(/^[+−]/, "");

/**
 * The answer, first: what the calls cost and what they would have cost on the
 * target, as two rows of dots on one scale, and the difference in words.
 */
export function SwapHeadline({ swap, period, stale }: { swap: ModelSwap; period: string; stale: boolean }) {
  const { recordedCostUsd, simulatedCostUsd } = swap.totals;
  const max = Math.max(recordedCostUsd, simulatedCostUsd);
  const tone = toneOf(swap.totals);
  const diff = difference(swap.totals);
  const lit = tone === "more" ? styles.litMore : styles.litSave;

  return (
    <div className={[styles.headline, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
      <dl className={styles.rows}>
        <div className={styles.row}>
          <dt>Recorded</dt>
          <dd className={styles.figure}>
            <span className="num">{formatCost(recordedCostUsd)}</span>
          </dd>
          <dd className={styles.bar}>
            <DotRow value={recordedCostUsd} max={max} lit={styles.litRecorded} />
          </dd>
        </div>
        <div className={styles.row}>
          <dt>
            On <span className={styles.target}>{swap.target.model}</span>
          </dt>
          <dd className={styles.figure}>
            <span className="num">{formatCost(simulatedCostUsd)}</span>
          </dd>
          <dd className={styles.bar}>
            <DotRow value={simulatedCostUsd} max={max} lit={tone === "same" ? styles.litRecorded : lit} />
          </dd>
        </div>
      </dl>
      <p className={`${styles.verdict} ${tone === "save" ? styles.save : tone === "more" ? styles.more : ""}`}>
        {tone === "save" && (
          <>
            Saves <span className="num">{formatCost(-diff.usd)}</span> over {period}: {share(diff.share ?? 0)} less than
            recorded.
          </>
        )}
        {tone === "more" && (
          <>
            Costs <span className="num">{formatCost(diff.usd)}</span> more over {period}:{" "}
            {diff.share === null ? "the recorded calls cost nothing" : `${share(diff.share)} more than recorded`}.
          </>
        )}
        {tone === "same" && <>Costs the same as recorded over {period}.</>}
      </p>
      <p className={styles.method}>
        The recorded input and output tokens of each call, priced at {swap.target.model}&apos;s list price:{" "}
        <span className="num">{formatPrice(swap.target.inputPerMTok)}</span> in and{" "}
        <span className="num">{formatPrice(swap.target.outputPerMTok)}</span> out per million tokens. Another model counts tokens
        its own way and answers at its own length, so read this as an estimate.
      </p>
    </div>
  );
}

function latencyText(estimate: LatencyEstimate, which: "p50Ms" | "p95Ms"): string {
  const value = estimate[which];
  return value === null ? "–" : formatDuration(value);
}

/** Calls, tokens and latency of the swapped calls, with the target's latency where Pulse has seen it. */
export function SwapStats({ swap, period, stale }: { swap: ModelSwap; period: string; stale: boolean }) {
  const { recorded, target } = swap.latency;
  const known = target.calls > 0;
  const cached = (swap.totals.cacheReadTokens ?? 0) + (swap.totals.cacheWriteTokens ?? 0);
  return (
    <>
      <dl className={[styles.stats, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
        <div>
          <dt>Calls compared</dt>
          <dd className="num">{formatCount(swap.totals.calls)}</dd>
        </div>
        <div>
          <dt>Tokens in / out</dt>
          <dd className="num">
            {formatCount(swap.totals.inputTokens)} <span className="muted">/</span> {formatCount(swap.totals.outputTokens)}
          </dd>
        </div>
        <div>
          <dt>Median latency</dt>
          <dd className="num">
            <span className={styles.value}>{latencyText(recorded, "p50Ms")}</span> <span className={styles.arrow}>→</span>{" "}
            <span className={styles.value}>{latencyText(target, "p50Ms")}</span>
          </dd>
        </div>
        <div>
          <dt>p95 latency</dt>
          <dd className="num">
            <span className={styles.value}>{latencyText(recorded, "p95Ms")}</span> <span className={styles.arrow}>→</span>{" "}
            <span className={styles.value}>{latencyText(target, "p95Ms")}</span>
          </dd>
        </div>
      </dl>
      {cached > 0 && (
        <p className={styles.latencyNote}>
          <span className="num">{formatPercent(cached / Math.max(1, swap.totals.inputTokens))}</span> of the input was read
          from or written to the prompt cache.{" "}
          {(swap.target.cacheReadPerMTok ?? null) !== null
            ? `${swap.target.model} prices it at its own cache prices, as if it hit the cache as often.`
            : `${swap.target.model} has no cache prices, so it costs the input price there.`}
        </p>
      )}
      <p className={styles.latencyNote}>
        {known ? (
          <>
            Latency on {swap.target.model} is what its own <span className="num">{formatCount(target.calls)}</span>{" "}
            {target.calls === 1 ? "call" : "calls"} in this project took over {period}.
          </>
        ) : (
          <>
            This project made no calls to {swap.target.model} over {period}, so Pulse cannot estimate its latency.
          </>
        )}
      </p>
    </>
  );
}

/** A difference in cost with its share, coloured by direction; the sign says the same in words. */
export function DifferenceCell({ totals }: { totals: SwapTotals }) {
  const diff = difference(totals);
  const tone = toneOf(totals);
  return (
    <span className={styles.difference}>
      <span className={`num ${tone === "save" ? styles.save : tone === "more" ? styles.more : ""}`}>
        {formatDifference(diff.usd)}
      </span>
      {diff.share !== null && <span className="num muted">{formatShare(diff.share)}</span>}
    </span>
  );
}

export interface SwapRow {
  id: string;
  /** The row's name: a feature, a user or a model, usually a link to its traces. */
  head: ReactNode;
  totals: SwapTotals;
}

/** Groups of calls, costliest first: what they cost, what they would cost, and the difference. */
export function SwapTable({
  label,
  headLabel,
  target,
  rows,
  stale,
}: {
  label: string;
  headLabel: string;
  target: string;
  rows: readonly SwapRow[];
  stale: boolean;
}) {
  return (
    <div className={stale ? `${styles.wrap} ${styles.stale}` : styles.wrap}>
      <Table label={label}>
        <thead>
          <tr>
            <th scope="col">{headLabel}</th>
            <th scope="col" className={styles.right}>
              Calls
            </th>
            <th scope="col" className={styles.right}>
              Recorded
            </th>
            <th scope="col" className={styles.right}>
              On {target}
            </th>
            <th scope="col" className={styles.right}>
              Difference
            </th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => (
            <tr key={row.id}>
              <th scope="row" className={styles.headCell}>
                {row.head}
              </th>
              <td className={`num ${styles.right}`}>{formatCount(row.totals.calls)}</td>
              <td className={`num ${styles.right}`}>{formatCost(row.totals.recordedCostUsd)}</td>
              <td className={`num ${styles.right}`}>{formatCost(row.totals.simulatedCostUsd)}</td>
              <td className={styles.right}>
                <DifferenceCell totals={row.totals} />
              </td>
            </tr>
          ))}
        </tbody>
      </Table>
    </div>
  );
}

/** A link in a table's first column. */
export function RowLink({ href, children, mono = false }: { href: string; children: ReactNode; mono?: boolean }) {
  return (
    <Link className={`${styles.rowLink} ${mono ? styles.mono : ""}`} href={href}>
      {children}
    </Link>
  );
}

/** A model's name with its colour and provider, linking to its traces. */
export function ModelHead({ href, provider, model, note }: { href: string; provider: string; model: string; note?: string }) {
  return (
    <>
      <Link className={`${styles.rowLink} ${styles.mono}`} href={href}>
        <span className={styles.swatch} style={{ background: modelColor(model) }} aria-hidden="true" />
        <span>{model}</span>
      </Link>
      <span className={styles.provider}>
        {provider}
        {note && `, ${note}`}
      </span>
    </>
  );
}
