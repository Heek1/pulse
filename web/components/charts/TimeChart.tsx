"use client";

import {
  useEffect,
  useId,
  useRef,
  useState,
  type KeyboardEvent,
  type PointerEvent as ReactPointerEvent,
} from "react";
import { Table } from "@/components/ui/Page";
import { formatBucket, formatTick, niceTicks, timeTicks } from "@/lib/metrics";
import styles from "./TimeChart.module.css";

export interface ChartSeries {
  key: string;
  label: string;
  /** A CSS colour or var(). */
  color: string;
  /** One value per bucket; null where nothing was measured. */
  values: readonly (number | null)[];
}

export interface TimeChartProps {
  /** What the chart shows, such as "Cost per 15 minutes". It names the chart for screen readers. */
  label: string;
  /** Columns for one series of amounts; lines for one or more series of levels. */
  kind: "columns" | "lines";
  /** The start of each bucket in epoch milliseconds, evenly spaced. */
  times: readonly number[];
  /** The length of a bucket in milliseconds. */
  step: number;
  series: readonly ChartSeries[];
  /** Formats a value for the tooltip and the table. */
  format: (value: number) => string;
  /** Formats a value-axis tick; defaults to format. */
  formatAxis?: (value: number) => string;
  /** More about a bucket for its tooltip, such as how many calls it holds. */
  details?: (index: number) => string | null;
  /** True while newer data loads: the chart keeps its frame, dimmed. */
  stale?: boolean;
  height?: number;
}

const PAD_TOP = 12;
const PAD_RIGHT = 8;
const PAD_BOTTOM = 26;
/** Width of a JetBrains Mono digit at the 12px axis size, a little generous. */
const AXIS_CHAR = 7.4;
const MAX_COLUMN = 24;
const GAP = 2;
const RADIUS = 4;
/** Horizontal room each time label needs. */
const TICK_ROOM = 84;
/** Direct labels that would sit closer than this fall back to the legend. */
const LABEL_ROOM = 14;

/** Tracks an element's content width. */
function useWidth<T extends HTMLElement>() {
  const ref = useRef<T>(null);
  const [width, setWidth] = useState(0);
  useEffect(() => {
    const element = ref.current;
    if (!element) {
      return;
    }

    const observer = new ResizeObserver(([entry]) => setWidth(Math.floor(entry!.contentRect.width)));
    observer.observe(element);
    return () => observer.disconnect();
  }, []);
  return [ref, width] as const;
}

/** A column with a rounded top and a square foot on the baseline. */
function columnPath(left: number, top: number, width: number, base: number): string {
  const r = Math.max(0, Math.min(RADIUS, width / 2, base - top));
  return [
    `M${left} ${base}`,
    `V${top + r}`,
    `A${r} ${r} 0 0 1 ${left + r} ${top}`,
    `H${left + width - r}`,
    `A${r} ${r} 0 0 1 ${left + width} ${top + r}`,
    `V${base}`,
    "Z",
  ].join("");
}

function lastIndexWithData(series: readonly ChartSeries[]): number | null {
  for (let i = (series[0]?.values.length ?? 0) - 1; i >= 0; i--) {
    if (series.some((s) => s.values[i] !== null && s.values[i] !== undefined)) {
      return i;
    }
  }

  return null;
}

/**
 * A time chart drawn as SVG at its real width: columns for amounts, lines for
 * levels. Pointer and arrow keys read any bucket; the same numbers sit in a
 * table under the chart, so nothing depends on hovering or on colour.
 */
export function TimeChart({
  label,
  kind,
  times,
  step,
  series,
  format,
  formatAxis = format,
  details,
  stale = false,
  height = 200,
}: TimeChartProps) {
  const [frame, width] = useWidth<HTMLDivElement>();
  const [active, setActive] = useState<number | null>(null);
  const [byKeys, setByKeys] = useState(false);
  const hintId = useId();
  const count = times.length;

  const max = Math.max(0, ...series.flatMap((s) => s.values.map((v) => v ?? 0)));
  const ticks = niceTicks(max);
  const top = ticks[ticks.length - 1]!;
  // Not ticks.map(formatAxis): map would pass the index as a second argument, such as a locale.
  const tickLabels = ticks.map((tick) => formatAxis(tick));
  const left = Math.ceil(Math.max(...tickLabels.map((t) => t.length)) * AXIS_CHAR) + 14;
  const plotWidth = Math.max(0, width - left - PAD_RIGHT);
  const plotHeight = height - PAD_TOP - PAD_BOTTOM;
  const band = count > 0 ? plotWidth / count : 0;
  const base = PAD_TOP + plotHeight;
  const xAt = (i: number) => left + i * band;
  const yAt = (value: number) => PAD_TOP + plotHeight - (value / top) * plotHeight;
  const span = count * step;
  const xOfTime = (at: number) => left + ((at - (times[0] ?? 0)) / span) * plotWidth;
  const axis = count > 0 ? timeTicks(times[0]!, times[0]! + span, Math.max(2, Math.floor(plotWidth / TICK_ROOM))) : null;

  const valueText = (s: ChartSeries, i: number) => {
    const value = s.values[i];
    return value === null || value === undefined ? "No data" : format(value);
  };

  const describe = (i: number) =>
    [
      formatBucket(times[i]!, step),
      ...series.map((s) => `${s.label} ${valueText(s, i)}`),
      details?.(i) ?? null,
    ]
      .filter(Boolean)
      .join(". ");

  const pick = (event: ReactPointerEvent<SVGSVGElement>) => {
    if (band <= 0) {
      return;
    }

    const box = event.currentTarget.getBoundingClientRect();
    const index = Math.floor((event.clientX - box.left - left) / band);
    setByKeys(false);
    setActive(Math.min(count - 1, Math.max(0, index)));
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (count === 0) {
      return;
    }

    const page = Math.max(1, Math.round(count / 10));
    const current = active ?? lastIndexWithData(series) ?? count - 1;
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

  const shown = active !== null && active < count ? active : null;
  const centre = shown === null ? 0 : xAt(shown) + band / 2;
  const tooltipOnLeft = centre > width * 0.6;

  // Direct labels at the end of each line, unless two would collide.
  const ends =
    kind === "lines"
      ? series.map((s) => {
          for (let i = s.values.length - 1; i >= 0; i--) {
            const value = s.values[i];
            if (value !== null && value !== undefined) {
              return { s, x: xAt(i) + band / 2, y: yAt(value) };
            }
          }

          return null;
        })
      : [];
  const placed = ends.filter((e) => e !== null);
  const endLabels =
    series.length > 1 &&
    placed.every((a, i) => placed.every((b, j) => i === j || Math.abs(a.y - b.y) >= LABEL_ROOM))
      ? placed
      : [];

  const rows = times
    .map((_, i) => i)
    .filter((i) => series.some((s) => (kind === "lines" ? s.values[i] !== null : (s.values[i] ?? 0) > 0)));

  return (
    <div className={[styles.chart, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
      {series.length > 1 && (
        <ul className={styles.legend} aria-hidden="true">
          {series.map((s) => (
            <li key={s.key}>
              <span className={kind === "lines" ? styles.legendLine : styles.legendBox} style={{ background: s.color }} />
              {s.label}
            </li>
          ))}
        </ul>
      )}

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
            setActive(lastIndexWithData(series) ?? (count > 0 ? count - 1 : null));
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

            {axis?.ticks.map((at) => {
              const x = xOfTime(at);
              const anchor = x < left + 24 ? "start" : x > left + plotWidth - 24 ? "end" : "middle";
              return (
                <text key={at} className={styles.axisText} x={x} y={height - 6} textAnchor={anchor}>
                  {formatTick(at, axis.step)}
                </text>
              );
            })}

            {shown !== null && kind === "columns" && (
              <rect className={styles.band} x={xAt(shown)} y={PAD_TOP} width={band} height={plotHeight} />
            )}

            {kind === "columns" &&
              series.slice(0, 1).map((s) => {
                const columnWidth = Math.max(1, Math.min(MAX_COLUMN, band - GAP));
                return (
                  <g key={s.key} style={{ fill: s.color }}>
                    {s.values.map((value, i) => {
                      if (value === null || value <= 0) {
                        return null;
                      }

                      // Keep the smallest amounts visible as a sliver.
                      const columnTop = Math.min(yAt(value), base - 1.5);
                      return (
                        <path
                          key={times[i]}
                          className={i === shown ? `${styles.column} ${styles.columnActive}` : styles.column}
                          d={columnPath(xAt(i) + (band - columnWidth) / 2, columnTop, columnWidth, base)}
                        />
                      );
                    })}
                  </g>
                );
              })}

            {kind === "lines" &&
              series.map((s) => {
                let d = "";
                const lone: number[] = [];
                s.values.forEach((value, i) => {
                  if (value === null) {
                    return;
                  }

                  const before = s.values[i - 1];
                  const after = s.values[i + 1];
                  const joined = before !== null && before !== undefined;
                  d += `${joined ? "L" : "M"}${(xAt(i) + band / 2).toFixed(1)} ${yAt(value).toFixed(1)}`;
                  if (!joined && (after === null || after === undefined)) {
                    lone.push(i);
                  }
                });
                return (
                  <g key={s.key}>
                    <path className={styles.line} d={d} style={{ stroke: s.color }} />
                    {lone.map((i) => (
                      <circle key={i} className={styles.dot} cx={xAt(i) + band / 2} cy={yAt(s.values[i]!)} r={4} style={{ fill: s.color }} />
                    ))}
                  </g>
                );
              })}

            {endLabels.map((end) => (
              <text key={end.s.key} className={styles.endLabel} x={Math.min(end.x, left + plotWidth)} y={end.y - 8} textAnchor="end">
                {end.s.label}
              </text>
            ))}

            {shown !== null && kind === "lines" && (
              <g>
                <line className={styles.cross} x1={Math.round(centre) + 0.5} x2={Math.round(centre) + 0.5} y1={PAD_TOP} y2={base} />
                {series.map((s) => {
                  const value = s.values[shown];
                  return value === null || value === undefined ? null : (
                    <circle key={s.key} className={styles.dot} cx={centre} cy={yAt(value)} r={4} style={{ fill: s.color }} />
                  );
                })}
              </g>
            )}
          </svg>
        )}

        {shown !== null && width > 0 && (
          <div
            className={styles.tooltip}
            style={tooltipOnLeft ? { right: width - centre + 12 } : { left: centre + 12 }}
            aria-hidden="true"
          >
            <p className={styles.when}>{formatBucket(times[shown]!, step)}</p>
            <ul className={styles.rows}>
              {series.map((s) => (
                <li key={s.key}>
                  <span className={styles.key} style={{ background: s.color }} />
                  <strong className="num">{valueText(s, shown)}</strong>
                  <span className={styles.seriesName}>{s.label}</span>
                </li>
              ))}
            </ul>
            {details?.(shown) && <p className={styles.details}>{details(shown)}</p>}
          </div>
        )}
      </div>

      <p id={hintId} className="visually-hidden">
        Use the arrow keys to read each {kind === "columns" ? "column" : "point"}; the numbers are also in the table below.
      </p>
      <p className="visually-hidden" aria-live="polite">
        {byKeys && shown !== null ? describe(shown) : ""}
      </p>

      <details className={styles.data}>
        <summary>Show the numbers</summary>
        {rows.length === 0 ? (
          <p className={styles.none}>Nothing was measured in this window.</p>
        ) : (
          <Table label={`${label}, as a table`}>
            <thead>
              <tr>
                <th scope="col">Time</th>
                {series.map((s) => (
                  <th key={s.key} scope="col" className={styles.right}>
                    {s.label}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {rows.map((i) => (
                <tr key={times[i]}>
                  <th scope="row" className={styles.rowHead}>
                    {formatBucket(times[i]!, step)}
                  </th>
                  {series.map((s) => (
                    <td key={s.key} className={`num ${styles.right}`}>
                      {valueText(s, i)}
                    </td>
                  ))}
                </tr>
              ))}
            </tbody>
          </Table>
        )}
      </details>
    </div>
  );
}
