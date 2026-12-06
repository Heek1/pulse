"use client";

import { useEffect, useId, useRef, useState, type KeyboardEvent, type PointerEvent as ReactPointerEvent } from "react";
import { Table } from "@/components/ui/Page";
import { formatCount, formatWhole } from "@/lib/format";
import { formatBucket, formatTick, timeTicks } from "@/lib/metrics";
import { dotLevel, dotScale, type MatrixRow, type PrivacyMatrix as Matrix } from "@/lib/privacy";
import styles from "./PrivacyMatrix.module.css";

const ROW = 24;
const AXIS = 22;
/** The largest dot's radius: a matrix of lamps, not of blobs. */
const MAX_RADIUS = 8;
/** Room between neighbouring dots, so they never touch. */
const GAP = 3;
/** Horizontal room each time label needs. */
const TICK_ROOM = 72;
/** Radius of each level as a share of the largest dot, with a floor so the smallest stays visible. */
const RADII = [0, 0.4, 0.6, 0.8, 1] as const;
const FLOOR = [0, 2, 2.6, 3.2, 3.6] as const;

interface Cell {
  row: number;
  column: number;
}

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

function radius(level: number, largest: number): number {
  return level === 0 ? Math.min(1.5, largest) : Math.min(largest, Math.max(FLOOR[level]!, RADII[level]! * largest));
}

function Label({ row }: { row: MatrixRow }) {
  return (
    <>
      {row.warn && (
        <svg className={styles.warnIcon} viewBox="0 0 16 16" width="14" height="14" aria-hidden="true">
          <path d="M8 1.5 15 14H1z" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinejoin="round" />
          <path d="M8 6v3.6" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
          <circle cx="8" cy="11.8" r="0.9" fill="currentColor" />
        </svg>
      )}
      {row.custom ? <code>{row.label}</code> : row.label}
    </>
  );
}

/**
 * What was masked, as rows of kinds by columns of time: one dot per kind and
 * bucket, sized and shaded by its count. Pointer and arrow keys read any dot,
 * and the same numbers sit in a table underneath. It is drawn from counts
 * only: there is no value to show.
 */
export function PrivacyMatrix({
  label,
  matrix,
  per,
  stale = false,
}: {
  /** What the matrix shows, such as "Masked values by kind, per 6 hours". */
  label: string;
  matrix: Matrix;
  /** The length of a column in words, such as "6 hours". */
  per: string;
  stale?: boolean;
}) {
  const { times, step, rows, max } = matrix;
  const [strip, width] = useWidth<HTMLDivElement>();
  const [active, setActive] = useState<Cell | null>(null);
  const [byKeys, setByKeys] = useState(false);
  const hintId = useId();
  const count = times.length;
  const cell = count > 0 ? width / count : 0;
  const largest = Math.max(1, Math.min(MAX_RADIUS, (Math.min(cell, ROW) - GAP) / 2));
  const span = count * step;
  const axis = count > 0 && width > 0 ? timeTicks(times[0]!, times[0]! + span, Math.max(2, Math.floor(width / TICK_ROOM))) : null;
  const columnTotal = (column: number) => rows.reduce((sum, row) => sum + (row.values[column] ?? 0), 0);

  const lastColumnWithData = () => {
    for (let column = count - 1; column >= 0; column--) {
      if (columnTotal(column) > 0) {
        return column;
      }
    }

    return count - 1;
  };

  const shown = active !== null && active.row < rows.length && active.column < count ? active : null;

  const describe = ({ row, column }: Cell) => {
    const r = rows[row]!;
    const value = r.values[column] ?? 0;
    return `${formatBucket(times[column]!, step)}. ${r.label}: ${formatCount(value)} masked. ${formatCount(columnTotal(column))} across all kinds.`;
  };

  const pick = (event: ReactPointerEvent<SVGSVGElement>, row: number) => {
    if (cell <= 0) {
      return;
    }

    const box = event.currentTarget.getBoundingClientRect();
    const column = Math.min(count - 1, Math.max(0, Math.floor((event.clientX - box.left) / cell)));
    setByKeys(false);
    setActive({ row, column });
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (count === 0 || rows.length === 0) {
      return;
    }

    if (event.key === "Escape") {
      setActive(null);
      return;
    }

    const current = shown ?? { row: 0, column: lastColumnWithData() };
    const page = Math.max(1, Math.round(count / 6));
    const moves: Record<string, Cell> = {
      ArrowLeft: { ...current, column: current.column - 1 },
      ArrowRight: { ...current, column: current.column + 1 },
      ArrowUp: { ...current, row: current.row - 1 },
      ArrowDown: { ...current, row: current.row + 1 },
      PageUp: { ...current, column: current.column - page },
      PageDown: { ...current, column: current.column + page },
      Home: { ...current, column: 0 },
      End: { ...current, column: count - 1 },
    };
    const next = moves[event.key];
    if (next === undefined) {
      return;
    }

    event.preventDefault();
    setByKeys(true);
    setActive({
      row: Math.min(rows.length - 1, Math.max(0, next.row)),
      column: Math.min(count - 1, Math.max(0, next.column)),
    });
  };

  const scale = dotScale(max);
  const columns = times.map((_, i) => i).filter((i) => columnTotal(i) > 0);

  return (
    <div className={[styles.matrix, stale ? styles.stale : ""].filter(Boolean).join(" ")}>
      <div className={styles.key}>
        <p className={styles.keyText}>Each dot is {per}; the larger and lighter, the more was masked.</p>
        {scale.length > 0 && (
          <ul className={styles.scale} aria-label="Dot sizes">
            {scale.map((s) => (
              <li key={s.level}>
                <svg width="18" height="18" viewBox="0 0 18 18" aria-hidden="true">
                  <circle className={styles[`l${s.level}`]} cx="9" cy="9" r={radius(s.level, MAX_RADIUS)} />
                </svg>
                <span className="num">{s.from === s.to ? formatCount(s.from) : `${formatCount(s.from)}–${formatCount(s.to)}`}</span>
              </li>
            ))}
          </ul>
        )}
      </div>

      <div
        className={styles.frame}
        role="group"
        aria-label={label}
        aria-describedby={hintId}
        tabIndex={0}
        onKeyDown={onKeyDown}
        onFocus={() => {
          if (active === null && rows.length > 0 && count > 0) {
            setByKeys(true);
            setActive({ row: 0, column: lastColumnWithData() });
          }
        }}
        onBlur={() => {
          setActive(null);
          setByKeys(false);
        }}
        onPointerLeave={() => {
          if (!byKeys) {
            setActive(null);
          }
        }}
      >
        {rows.map((row, r) => (
          <div key={row.key || " other"} className={[styles.row, row.warn ? styles.warn : ""].filter(Boolean).join(" ")}>
            <span className={styles.name}>
              <Label row={row} />
            </span>
            <span className={`num ${styles.total}`}>{formatWhole(row.total)}</span>
            <div className={styles.strip}>
              {width > 0 && (
                <svg
                  className={styles.svg}
                  width={width}
                  height={ROW}
                  viewBox={`0 0 ${width} ${ROW}`}
                  aria-hidden="true"
                  onPointerMove={(event) => pick(event, r)}
                  onPointerDown={(event) => pick(event, r)}
                >
                  {shown !== null && (
                    <rect className={styles.band} x={shown.column * cell} y={0} width={cell} height={ROW} />
                  )}
                  {row.values.map((value, column) => {
                    const level = dotLevel(value, max);
                    return (
                      <circle
                        key={times[column]}
                        className={level === 0 ? styles.empty : styles[`l${level}`]}
                        cx={column * cell + cell / 2}
                        cy={ROW / 2}
                        r={radius(level, largest)}
                      />
                    );
                  })}
                  {shown !== null && shown.row === r && (
                    <circle className={styles.ring} cx={shown.column * cell + cell / 2} cy={ROW / 2} r={largest + 2.5} />
                  )}
                </svg>
              )}

              {shown !== null && shown.row === r && width > 0 && (
                <div
                  className={styles.tooltip}
                  style={
                    shown.column * cell + cell / 2 > width * 0.6
                      ? { right: width - shown.column * cell - cell / 2 - 12 }
                      : { left: shown.column * cell + cell / 2 - 12 }
                  }
                  aria-hidden="true"
                >
                  <p className={styles.when}>{formatBucket(times[shown.column]!, step)}</p>
                  <p className={styles.value}>
                    <strong className="num">{formatCount(row.values[shown.column] ?? 0)}</strong> <Label row={row} />
                  </p>
                  <p className={styles.details}>{formatCount(columnTotal(shown.column))} across all kinds</p>
                </div>
              )}
            </div>
          </div>
        ))}

        <div className={styles.axisRow} aria-hidden="true">
          <div ref={strip} className={styles.strip}>
            {axis && (
              <svg className={styles.svg} width={width} height={AXIS} viewBox={`0 0 ${width} ${AXIS}`}>
                {axis.ticks.map((at) => {
                  const x = ((at - times[0]!) / span) * width;
                  const anchor = x < 24 ? "start" : x > width - 24 ? "end" : "middle";
                  return (
                    <text key={at} className={styles.axisText} x={x} y={AXIS - 6} textAnchor={anchor}>
                      {formatTick(at, axis.step)}
                    </text>
                  );
                })}
              </svg>
            )}
          </div>
        </div>
      </div>

      <p id={hintId} className="visually-hidden">
        Use the arrow keys to move between dots: left and right through time, up and down through the kinds. The numbers are
        also in the table below.
      </p>
      <p className="visually-hidden" aria-live="polite">
        {byKeys && shown !== null ? describe(shown) : ""}
      </p>

      <details className={styles.data}>
        <summary>Show the numbers</summary>
        {columns.length === 0 ? (
          <p className={styles.none}>Nothing was masked in this window.</p>
        ) : (
          <Table label={`${label}, as a table`}>
            <thead>
              <tr>
                <th scope="col">Time</th>
                {rows.map((row) => (
                  <th key={row.key || " other"} scope="col" className={styles.right}>
                    {row.label}
                  </th>
                ))}
                <th scope="col" className={styles.right}>
                  All kinds
                </th>
              </tr>
            </thead>
            <tbody>
              {columns.map((column) => (
                <tr key={times[column]}>
                  <th scope="row" className={styles.rowHead}>
                    {formatBucket(times[column]!, step)}
                  </th>
                  {rows.map((row) => (
                    <td key={row.key || " other"} className={`num ${styles.right}`}>
                      {formatCount(row.values[column] ?? 0)}
                    </td>
                  ))}
                  <td className={`num ${styles.right}`}>{formatCount(columnTotal(column))}</td>
                </tr>
              ))}
            </tbody>
          </Table>
        )}
      </details>
    </div>
  );
}
