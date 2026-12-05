"use client";

import { useId, type SelectHTMLAttributes } from "react";
import { RANGES, type TraceRange } from "@/lib/traceFilters";
import styles from "./Controls.module.css";

/** The time range shared by the traces list and the Models page: a segmented control of radio buttons. */
export function RangePicker({ value, onChange }: { value: TraceRange; onChange: (range: TraceRange) => void }) {
  const name = useId();
  return (
    <fieldset className={styles.range}>
      <legend className="visually-hidden">Time range</legend>
      {RANGES.map((range) => (
        <label key={range.value} className={styles.rangeOption}>
          <input type="radio" name={name} value={range.value} checked={value === range.value} onChange={() => onChange(range.value)} />
          <span aria-hidden="true">{range.value}</span>
          <span className="visually-hidden">Last {range.label}</span>
        </label>
      ))}
    </fieldset>
  );
}

/** A compact select for filter bars; it needs an aria-label, since it has no visible label. */
export function Select({ className, ...props }: SelectHTMLAttributes<HTMLSelectElement> & { "aria-label": string }) {
  return <select {...props} className={[styles.select, className].filter(Boolean).join(" ")} />;
}
