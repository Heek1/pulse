"use client";

import { useMemo, useRef, useState, type KeyboardEvent } from "react";
import { Button } from "@/components/ui/Button";
import { Badge } from "@/components/ui/States";
import type { Span, SpanEval, Trace } from "@/lib/api/types";
import { GUARD_LABEL } from "@/lib/budget";
import { checksText } from "@/lib/evals";
import { formatDuration } from "@/lib/format";
import { modelColor } from "@/lib/modelColor";
import { useHotkeys } from "@/lib/useHotkeys";
import { parentIds, timeline, timeTicks, waterfallRows, type WaterfallRow } from "@/lib/waterfall";
import { KindTag, kindLabel } from "./Labels";
import styles from "./Waterfall.module.css";

interface WaterfallProps {
  trace: Trace;
  spans: Span[];
  /** The evaluators' results by span (docs/decisions/0044). */
  checks?: ReadonlyMap<string, readonly SpanEval[]>;
  selectedId: string | null;
  onSelect: (spanId: string | null) => void;
}

/** Model calls take their model's colour; failures are red; other steps stay grey. */
function barColor(span: Span): string | undefined {
  if (span.status === "error") {
    return "var(--error)";
  }

  return span.kind === "llm" && span.model ? modelColor(span.model) : undefined;
}

const NO_CHECKS: readonly SpanEval[] = [];

function failedChecks(checks: readonly SpanEval[]): number {
  return checks.filter((check) => !check.passed).length;
}

function rowLabel(span: Span, checks: readonly SpanEval[]): string {
  const parts = [kindLabel(span.kind), formatDuration(span.durationMs)];
  if (span.model) {
    parts.push(span.model);
  }

  if (span.status === "error") {
    parts.push("failed");
  }

  if (checks.length > 0) {
    parts.push(checksText(checks));
  }

  return parts.join(", ");
}

export function Waterfall({ trace, spans, checks, selectedId, onSelect }: WaterfallProps) {
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(() => new Set());
  const list = useRef<HTMLUListElement>(null);
  const line = useMemo(() => timeline(trace, spans), [trace, spans]);
  const rows = useMemo(() => waterfallRows(spans, collapsed, line), [spans, collapsed, line]);
  const parents = useMemo(() => parentIds(spans), [spans]);
  const ticks = timeTicks(line.totalMs);
  // One row is in the Tab order: the selected one, or the first while it is folded away.
  const tabStop = rows.some((row) => row.span.spanId === selectedId) ? selectedId : (rows[0]?.span.spanId ?? null);

  function toggle(spanId: string, open?: boolean) {
    setCollapsed((current) => {
      const next = new Set(current);
      if (open ?? next.has(spanId)) {
        next.delete(spanId);
      } else {
        next.add(spanId);
      }

      return next;
    });
  }

  function focusRow(spanId: string) {
    onSelect(spanId);
    const button = list.current?.querySelector<HTMLButtonElement>(`button[data-span-id="${CSS.escape(spanId)}"]`);
    button?.focus();
    button?.closest("li")?.scrollIntoView({ block: "nearest" });
  }

  function step(by: number) {
    const index = rows.findIndex((row) => row.span.spanId === selectedId);
    const next = rows[index === -1 ? (by > 0 ? 0 : rows.length - 1) : Math.min(Math.max(index + by, 0), rows.length - 1)];
    if (next) {
      focusRow(next.span.spanId);
    }
  }

  function onKeyDown(event: KeyboardEvent<HTMLUListElement>) {
    const index = rows.findIndex((row) => row.span.spanId === selectedId);
    const row: WaterfallRow | undefined = rows[index];
    const handled = (() => {
      switch (event.key) {
        case "ArrowDown":
          step(1);
          return true;
        case "ArrowUp":
          step(-1);
          return true;
        case "Home":
          step(-rows.length);
          return true;
        case "End":
          step(rows.length);
          return true;
        case "ArrowLeft":
          if (row?.hasChildren && !collapsed.has(row.span.spanId)) {
            toggle(row.span.spanId, false);
          } else if (row?.span.parentSpanId && rows.some((r) => r.span.spanId === row.span.parentSpanId)) {
            focusRow(row.span.parentSpanId);
          }
          return true;
        case "ArrowRight":
          if (row?.hasChildren && collapsed.has(row.span.spanId)) {
            toggle(row.span.spanId, true);
          } else if (row?.hasChildren) {
            step(1);
          }
          return true;
        default:
          return false;
      }
    })();
    if (handled) {
      event.preventDefault();
    }
  }

  useHotkeys({
    j: (event) => {
      event.preventDefault();
      step(1);
    },
    k: (event) => {
      event.preventDefault();
      step(-1);
    },
  });

  return (
    <section className={styles.waterfall} aria-labelledby="waterfall-title">
      <div className={styles.toolbar}>
        <h2 id="waterfall-title" className={styles.title}>
          Waterfall
        </h2>
        {parents.length > 0 && (
          <div className={styles.tools}>
            <Button size="sm" variant="ghost" onClick={() => setCollapsed(new Set())} disabled={collapsed.size === 0}>
              Expand all
            </Button>
            <Button size="sm" variant="ghost" onClick={() => setCollapsed(new Set(parents))} disabled={collapsed.size === parents.length}>
              Collapse all
            </Button>
          </div>
        )}
      </div>

      <div className={styles.frame}>
        <div className={styles.axis} aria-hidden="true">
          <span className={styles.axisLabel}>Span</span>
          <span className={styles.axisTrack}>
            {ticks.map((tick) => (
              <span key={tick.at} className={styles.tick} style={{ left: `${tick.at}%` }} data-edge={tick.at === 100 || undefined}>
                {tick.label}
              </span>
            ))}
          </span>
          <span className={styles.axisDuration}>Duration</span>
        </div>

        <ul ref={list} className={styles.rows} aria-label="Spans, in order" onKeyDown={onKeyDown}>
          {rows.map((row) => {
            const { span } = row;
            const spanChecks = checks?.get(span.spanId) ?? NO_CHECKS;
            const selected = span.spanId === selectedId;
            const isCollapsed = collapsed.has(span.spanId);
            return (
              <li
                key={span.spanId}
                className={styles.row}
                data-selected={selected || undefined}
                data-error={span.status === "error" || undefined}
                onClick={() => onSelect(span.spanId)}
              >
                <div className={styles.label} style={{ paddingLeft: `${Math.min(span.depth, 24) * 14}px` }}>
                  {row.hasChildren ? (
                    <button
                      type="button"
                      className={styles.toggle}
                      tabIndex={-1}
                      aria-expanded={!isCollapsed}
                      aria-label={`${isCollapsed ? "Expand" : "Collapse"} ${span.name}`}
                      onClick={(event) => {
                        event.stopPropagation();
                        toggle(span.spanId);
                      }}
                    >
                      <svg viewBox="0 0 12 12" aria-hidden="true" focusable="false">
                        <path d="m4.5 3 3 3-3 3" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
                      </svg>
                    </button>
                  ) : (
                    <span className={styles.leaf} aria-hidden="true" />
                  )}
                  <button
                    type="button"
                    className={styles.select}
                    aria-pressed={selected}
                    data-span-id={span.spanId}
                    tabIndex={span.spanId === tabStop ? 0 : -1}
                    onClick={(event) => {
                      event.stopPropagation();
                      onSelect(span.spanId);
                    }}
                  >
                    <KindTag kind={span.kind} />
                    <span className={styles.name}>{span.name}</span>
                    {span.guard && (
                      <span className={styles.guard}>
                        <Badge tone={span.guard.action === "block" ? "error" : "warn"}>{GUARD_LABEL[span.guard.action]}</Badge>
                      </span>
                    )}
                    {failedChecks(spanChecks) > 0 && (
                      <span className={styles.guard} aria-hidden="true">
                        <Badge tone="warn">{failedChecks(spanChecks) === 1 ? "Check failed" : `${failedChecks(spanChecks)} checks failed`}</Badge>
                      </span>
                    )}
                    <span className="visually-hidden">, {rowLabel(span, spanChecks)}</span>
                  </button>
                </div>
                <div className={styles.track} aria-hidden="true">
                  <span
                    className={styles.bar}
                    style={{ left: `${row.offset}%`, width: `${row.width}%`, background: barColor(span) }}
                  />
                </div>
                <div className={`${styles.duration} num`} aria-hidden="true">
                  {formatDuration(span.durationMs)}
                </div>
              </li>
            );
          })}
        </ul>
      </div>
      <p className={styles.keys}>
        <kbd>J</kbd> <kbd>K</kbd> or arrows move, <kbd>←</kbd> <kbd>→</kbd> fold, <kbd>Esc</kbd> closes the details
      </p>
    </section>
  );
}
