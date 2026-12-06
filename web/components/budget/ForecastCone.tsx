"use client";

import { useId, useState, type KeyboardEvent, type PointerEvent as ReactPointerEvent } from "react";
import { Table } from "@/components/ui/Page";
import type { BudgetPeriodStatus } from "@/lib/api/types";
import { coneMax, coneSteps, describeStep, formatStepTime, type ConeStep } from "@/lib/budget";
import { formatCost } from "@/lib/format";
import { formatTick, niceTicks, timeTicks } from "@/lib/metrics";
import { useWidth } from "@/lib/useWidth";
import styles from "./ForecastCone.module.css";

const PAD_TOP = 22;
const PAD_RIGHT = 10;
const PAD_BOTTOM = 26;
/** Width of a JetBrains Mono digit at the 12px axis size, a little generous. */
const AXIS_CHAR = 7.4;
/** Horizontal room each time label needs. */
const TICK_ROOM = 72;
/** Pointer positions this close to a step pick it. */
const PICK_ROOM = 40;

export interface ForecastConeProps {
  /** What the chart shows, such as "This month's spend and forecast". It names the chart for screen readers. */
  label: string;
  period: BudgetPeriodStatus;
  /** True while newer data loads: the chart keeps its frame, dimmed. */
  stale?: boolean;
  height?: number;
}

/** A path through points, skipping none. */
function line(points: readonly (readonly [number, number])[]): string {
  return points.map(([x, y], i) => `${i === 0 ? "M" : "L"}${x.toFixed(1)} ${y.toFixed(1)}`).join("");
}

/** The UTC offset: periods are UTC days and months, so the axis is too. */
const UTC = () => 0;

interface TimeLabel {
  at: number;
  x: number;
  text: string;
  anchor: "start" | "middle" | "end";
}

/**
 * Anchors time labels inside the plot and drops any that would touch the one
 * before it: localised dates ("3 груд.") can be wider than the room planned.
 */
function layoutTimeLabels(labels: readonly Omit<TimeLabel, "anchor">[], from: number, to: number): TimeLabel[] {
  const kept: TimeLabel[] = [];
  let lastEnd = -Infinity;
  for (const label of labels) {
    const half = (label.text.length * AXIS_CHAR) / 2;
    const anchor = label.x - half < from ? "start" : label.x + half > to ? "end" : "middle";
    const begin = anchor === "start" ? label.x : anchor === "end" ? label.x - 2 * half : label.x - half;
    if (begin < lastEnd + 8) {
      continue;
    }

    kept.push({ ...label, anchor });
    lastEnd = begin + 2 * half;
  }

  return kept;
}

/**
 * Spend so far as a line, and where the period is heading as a cone of dots
 * from now to its end: the 10th to 90th percentile around a dashed expected
 * line. Dots above the limit turn amber, spend above it red. Pointer and arrow
 * keys read every step; the same numbers sit in a table under the chart.
 */
export function ForecastCone({ label, period, stale = false, height = 240 }: ForecastConeProps) {
  const [frame, width] = useWidth<HTMLDivElement>();
  const [active, setActive] = useState<number | null>(null);
  const [byKeys, setByKeys] = useState(false);
  const rawId = useId();
  const id = rawId.replace(/[^a-zA-Z0-9_-]/g, "");
  const hintId = `${id}-hint`;

  const steps = coneSteps(period);
  const count = steps.length;
  const start = Date.parse(period.start);
  const end = Date.parse(period.end);
  const nowIndex = steps.findIndex((s) => s.now);

  const ticks = niceTicks(coneMax(period));
  const top = ticks[ticks.length - 1]!;
  const tickLabels = ticks.map((tick) => formatCost(tick));
  const left = Math.ceil(Math.max(...tickLabels.map((t) => t.length)) * AXIS_CHAR) + 14;
  const plotWidth = Math.max(0, width - left - PAD_RIGHT);
  const plotHeight = height - PAD_TOP - PAD_BOTTOM;
  const base = PAD_TOP + plotHeight;
  const xAt = (at: number) => left + ((at - start) / Math.max(1, end - start)) * plotWidth;
  const yAt = (usd: number) => PAD_TOP + plotHeight - (Math.min(usd, top) / top) * plotHeight;
  // Every second (third, …) tick until every label fits, so the ones left stay evenly spaced.
  const axis = timeTicks(start, end, Math.max(2, Math.floor(plotWidth / TICK_ROOM)), UTC);
  let timeLabels: TimeLabel[] = [];
  for (let every = 1; every <= Math.max(1, axis.ticks.length); every++) {
    const ticks = axis.ticks.filter((_, i) => i % every === 0);
    timeLabels = layoutTimeLabels(
      ticks.map((at) => ({ at, x: xAt(at), text: formatTick(at, axis.step, undefined, "UTC") })),
      left,
      left + plotWidth,
    );
    if (timeLabels.length === ticks.length) {
      break;
    }
  }

  const spent = steps.filter((s) => s.spent !== null).map((s) => [xAt(s.at), yAt(s.spent!)] as const);
  const forecast = steps.filter((s) => s.mid !== null);
  const upper = forecast.map((s) => [xAt(s.at), yAt(s.high!)] as const);
  const lower = forecast.map((s) => [xAt(s.at), yAt(s.low!)] as const).reverse();
  const cone = upper.length > 1 ? `${line([...upper, ...lower])}Z` : "";
  const expected = line(forecast.map((s) => [xAt(s.at), yAt(s.mid!)] as const));
  const limit = period.limitUsd;
  const limitY = limit === null ? null : yAt(limit);
  const nowX = nowIndex >= 0 ? xAt(steps[nowIndex]!.at) : null;

  const pick = (event: ReactPointerEvent<SVGSVGElement>) => {
    const box = event.currentTarget.getBoundingClientRect();
    const x = event.clientX - box.left;
    let nearest = 0;
    steps.forEach((step, i) => {
      if (Math.abs(xAt(step.at) - x) < Math.abs(xAt(steps[nearest]!.at) - x)) {
        nearest = i;
      }
    });
    setByKeys(false);
    setActive(Math.abs(xAt(steps[nearest]!.at) - x) <= Math.max(PICK_ROOM, plotWidth / count) ? nearest : null);
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (count === 0) {
      return;
    }

    const current = active ?? Math.max(0, nowIndex);
    const page = Math.max(1, Math.round(count / 6));
    const moves: Record<string, number> = {
      ArrowLeft: current - 1,
      ArrowRight: current + 1,
      PageUp: current - page,
      PageDown: current + page,
      Home: 0,
      End: count - 1,
    };
    if (event.key === "Escape") {
      setActive(null);
      return;
    }

    const next = moves[event.key];
    if (next === undefined) {
      return;
    }

    event.preventDefault();
    setByKeys(true);
    setActive(Math.min(count - 1, Math.max(0, next)));
  };

  const shown: ConeStep | null = active !== null && active < count ? steps[active]! : null;
  const shownX = shown === null ? 0 : xAt(shown.at);
  const tooltipOnLeft = shownX > width * 0.6;

  return (
    <div className={[styles.chart, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
      <ul className={styles.legend} aria-hidden="true">
        <li>
          <span className={styles.keySpent} />
          Spent
        </li>
        <li>
          <span className={styles.keyExpected} />
          Expected
        </li>
        <li>
          <span className={styles.keyCone} />
          Likely range
        </li>
        {limit !== null && (
          <li>
            <span className={styles.keyLimit} />
            Limit
          </li>
        )}
      </ul>

      <div
        ref={frame}
        className={styles.frame}
        style={{ height }}
        role="group"
        aria-label={label}
        aria-describedby={hintId}
        tabIndex={0}
        onKeyDown={onKeyDown}
        onFocus={() => {
          if (active === null) {
            setByKeys(true);
            setActive(nowIndex >= 0 ? nowIndex : count - 1);
          }
        }}
        onBlur={() => {
          setActive(null);
          setByKeys(false);
        }}
      >
        {width > 0 && count > 0 && (
          <svg
            className={styles.svg}
            width={width}
            height={height}
            viewBox={`0 0 ${width} ${height}`}
            aria-hidden="true"
            onPointerMove={pick}
            onPointerDown={pick}
            onPointerLeave={() => {
              if (!byKeys) {
                setActive(null);
              }
            }}
          >
            <defs>
              <pattern id={`${id}-dots`} width="5" height="5" patternUnits="userSpaceOnUse">
                <circle className={styles.dotInk} cx="2.5" cy="2.5" r="1.1" />
              </pattern>
              <pattern id={`${id}-over`} width="5" height="5" patternUnits="userSpaceOnUse">
                <circle className={styles.dotOver} cx="2.5" cy="2.5" r="1.3" />
              </pattern>
              {limitY !== null && (
                <clipPath id={`${id}-above`}>
                  <rect x={left} y={0} width={plotWidth + PAD_RIGHT} height={Math.max(0, limitY)} />
                </clipPath>
              )}
            </defs>

            {ticks.map((tick, i) => {
              const y = Math.round(yAt(tick)) + 0.5;
              return (
                <g key={tick}>
                  <line className={tick === 0 ? styles.base : styles.grid} x1={left} x2={left + plotWidth} y1={y} y2={y} />
                  <text className={styles.axisText} x={left - 8} y={y} textAnchor="end" dominantBaseline="middle">
                    {tickLabels[i]}
                  </text>
                </g>
              );
            })}

            {timeLabels.map(({ at, x, text, anchor }) => (
              <text key={at} className={styles.axisText} x={x} y={height - 6} textAnchor={anchor}>
                {text}
              </text>
            ))}

            {cone && (
              <>
                <path className={styles.coneFill} d={cone} />
                <path d={cone} fill={`url(#${id}-dots)`} />
                {limitY !== null && <path d={cone} fill={`url(#${id}-over)`} clipPath={`url(#${id}-above)`} />}
                {/* Its edges, so a narrow cone still reads as a range. */}
                <path className={styles.coneEdge} d={line(upper)} />
                <path className={styles.coneEdge} d={line(lower)} />
              </>
            )}

            {forecast.length > 1 && <path className={styles.expected} d={expected} />}

            {limitY !== null && (
              <g>
                <line className={styles.limit} x1={left} x2={left + plotWidth} y1={Math.round(limitY) + 0.5} y2={Math.round(limitY) + 0.5} />
                <text className={styles.limitText} x={left + 6} y={limitY - 6}>
                  Limit {formatCost(limit!)}
                </text>
              </g>
            )}

            {nowX !== null && (
              <g>
                <line className={styles.now} x1={Math.round(nowX) + 0.5} x2={Math.round(nowX) + 0.5} y1={PAD_TOP - 4} y2={base} />
                <text className={styles.nowText} x={nowX} y={PAD_TOP - 8} textAnchor={nowX > left + plotWidth - 30 ? "end" : "middle"}>
                  now
                </text>
              </g>
            )}

            {spent.length > 0 && (
              <>
                <path className={styles.spent} d={line(spent)} />
                {limitY !== null && <path className={styles.spentOver} d={line(spent)} clipPath={`url(#${id}-above)`} />}
                <circle
                  className={styles.nowDot}
                  cx={spent[spent.length - 1]![0]}
                  cy={spent[spent.length - 1]![1]}
                  r={4}
                />
              </>
            )}

            {shown !== null && (
              <g>
                <line className={styles.cross} x1={Math.round(shownX) + 0.5} x2={Math.round(shownX) + 0.5} y1={PAD_TOP} y2={base} />
                {shown.spent !== null && <circle className={styles.markSpent} cx={shownX} cy={yAt(shown.spent)} r={4} />}
                {shown.mid !== null && shown.spent === null && (
                  <>
                    <line className={styles.rangeTick} x1={shownX} x2={shownX} y1={yAt(shown.high!)} y2={yAt(shown.low!)} />
                    <circle className={styles.markExpected} cx={shownX} cy={yAt(shown.mid)} r={4} />
                  </>
                )}
              </g>
            )}
          </svg>
        )}

        {shown !== null && width > 0 && (
          <div
            className={styles.tooltip}
            style={tooltipOnLeft ? { right: width - shownX + 12 } : { left: shownX + 12 }}
            aria-hidden="true"
          >
            <p className={styles.when}>{shown.now ? `Now, ${formatStepTime(shown.at)}` : formatStepTime(shown.at)}</p>
            <ul className={styles.rows}>
              {shown.spent !== null ? (
                <li>
                  <span className={styles.keySpent} />
                  <strong className="num">{formatCost(shown.spent)}</strong>
                  <span className={styles.rowName}>spent</span>
                </li>
              ) : (
                <>
                  <li>
                    <span className={styles.keyExpected} />
                    <strong className="num">{formatCost(shown.mid!)}</strong>
                    <span className={styles.rowName}>expected</span>
                  </li>
                  <li>
                    <span className={styles.keyCone} />
                    <strong className="num">
                      {formatCost(shown.low!)} – {formatCost(shown.high!)}
                    </strong>
                    <span className={styles.rowName}>likely</span>
                  </li>
                </>
              )}
            </ul>
            {limit !== null && <p className={styles.details}>Limit {formatCost(limit)}</p>}
          </div>
        )}
      </div>

      <p id={hintId} className="visually-hidden">
        Use the arrow keys to read spend so far and the forecast step by step; the numbers are also in the table below.
      </p>
      <p className="visually-hidden" aria-live="polite">
        {byKeys && shown !== null ? describeStep(shown) : ""}
      </p>

      <details className={styles.data}>
        <summary>Show the numbers</summary>
        <Table label={`${label}, as a table`}>
          <thead>
            <tr>
              <th scope="col">Time (UTC)</th>
              <th scope="col" className={styles.right}>
                Spent
              </th>
              <th scope="col" className={styles.right}>
                Expected
              </th>
              <th scope="col" className={styles.right}>
                Likely range
              </th>
            </tr>
          </thead>
          <tbody>
            {steps.map((step) => (
              <tr key={step.at}>
                <th scope="row" className={styles.rowHead}>
                  {step.now ? `Now, ${formatStepTime(step.at)}` : formatStepTime(step.at)}
                </th>
                <td className={`num ${styles.right}`}>{step.spent === null ? "" : formatCost(step.spent)}</td>
                <td className={`num ${styles.right}`}>{step.mid === null || step.spent !== null ? "" : formatCost(step.mid)}</td>
                <td className={`num ${styles.right}`}>
                  {step.mid === null || step.spent !== null ? "" : `${formatCost(step.low!)} – ${formatCost(step.high!)}`}
                </td>
              </tr>
            ))}
          </tbody>
        </Table>
      </details>
    </div>
  );
}
