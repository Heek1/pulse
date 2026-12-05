"use client";

import { useEffect, useId, useState, type RefObject } from "react";
import { Button } from "@/components/ui/Button";
import { hasNarrowingFilters, RANGES, type TraceFilters as Filters } from "@/lib/traceFilters";
import styles from "./TraceFilters.module.css";

interface TraceFiltersProps {
  filters: Filters;
  onChange: (filters: Filters) => void;
  /** Models seen in the window, for the model menu. */
  models: string[];
  live: boolean;
  onLiveChange: (live: boolean) => void;
  liveFailed: boolean;
  refreshing: boolean;
  onRefresh: () => void;
  searchRef: RefObject<HTMLInputElement | null>;
}

/** Waits for a pause in typing before searching, so each key press is not a request. */
const SEARCH_DELAY_MS = 300;

function NameSearch({ filters, onChange, searchRef }: Pick<TraceFiltersProps, "filters" | "onChange" | "searchRef">) {
  const [draft, setDraft] = useState(filters.name ?? "");
  const [seen, setSeen] = useState(filters.name);
  const [sent, setSent] = useState(filters.name);

  // The name changed from outside (back button, "Clear filters"): show it.
  if (seen !== filters.name) {
    setSeen(filters.name);
    if (filters.name !== sent) {
      setDraft(filters.name ?? "");
    }
  }

  useEffect(() => {
    const name = draft.trim() || undefined;
    if (name === filters.name) {
      return;
    }

    const timer = window.setTimeout(() => {
      setSent(name);
      onChange({ ...filters, name });
    }, SEARCH_DELAY_MS);
    return () => window.clearTimeout(timer);
  }, [draft, filters, onChange]);

  return (
    <div className={styles.search}>
      <svg className={styles.searchIcon} viewBox="0 0 16 16" aria-hidden="true" focusable="false">
        <circle cx="7" cy="7" r="4.5" fill="none" stroke="currentColor" strokeWidth="1.5" />
        <path d="m10.5 10.5 3 3" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
      </svg>
      <input
        ref={searchRef}
        type="search"
        className={styles.searchInput}
        aria-label="Search trace names"
        placeholder="Search names"
        value={draft}
        maxLength={200}
        onChange={(event) => setDraft(event.target.value)}
        onKeyDown={(event) => {
          if (event.key === "Escape") {
            event.preventDefault();
            if (draft) {
              setDraft("");
            } else {
              event.currentTarget.blur();
            }
          }
        }}
      />
      <kbd className={styles.kbd} aria-hidden="true">
        /
      </kbd>
    </div>
  );
}

function RangePicker({ filters, onChange }: Pick<TraceFiltersProps, "filters" | "onChange">) {
  const name = useId();
  return (
    <fieldset className={styles.range}>
      <legend className="visually-hidden">Time range</legend>
      {RANGES.map((range) => (
        <label key={range.value} className={styles.rangeOption}>
          <input
            type="radio"
            name={name}
            value={range.value}
            checked={filters.range === range.value}
            onChange={() => onChange({ ...filters, range: range.value })}
          />
          <span aria-hidden="true">{range.value}</span>
          <span className="visually-hidden">Last {range.label}</span>
        </label>
      ))}
    </fieldset>
  );
}

function Chips({ filters, onChange }: Pick<TraceFiltersProps, "filters" | "onChange">) {
  const chips = [
    ...(filters.user ? [{ label: "User", value: filters.user, clear: () => onChange({ ...filters, user: undefined }) }] : []),
    ...(filters.session
      ? [{ label: "Session", value: filters.session, clear: () => onChange({ ...filters, session: undefined }) }]
      : []),
    ...filters.tags.map((tag) => ({
      label: "Tag",
      value: tag,
      clear: () => onChange({ ...filters, tags: filters.tags.filter((t) => t !== tag) }),
    })),
  ];

  if (chips.length === 0 && !hasNarrowingFilters(filters)) {
    return null;
  }

  return (
    <div className={styles.chips}>
      {chips.length > 0 && (
        <ul className={styles.chipList} aria-label="Active filters">
          {chips.map((chip) => (
            <li key={`${chip.label}:${chip.value}`} className={styles.chip}>
              <span className={styles.chipLabel}>{chip.label}</span>
              <span className={styles.chipValue}>{chip.value}</span>
              <button type="button" className={styles.chipRemove} onClick={chip.clear} aria-label={`Remove ${chip.label.toLowerCase()} ${chip.value}`}>
                <svg viewBox="0 0 12 12" aria-hidden="true" focusable="false">
                  <path d="m3 3 6 6M9 3l-6 6" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
                </svg>
              </button>
            </li>
          ))}
        </ul>
      )}
      <button type="button" className={styles.clear} onClick={() => onChange({ range: filters.range, tags: [] })}>
        Clear filters
      </button>
    </div>
  );
}

export function TraceFilters(props: TraceFiltersProps) {
  const { filters, onChange, models, live, onLiveChange, liveFailed, refreshing, onRefresh, searchRef } = props;
  const modelOptions = filters.model && !models.includes(filters.model) ? [filters.model, ...models] : models;

  return (
    <div className={styles.bar}>
      <div className={styles.row}>
        <NameSearch filters={filters} onChange={onChange} searchRef={searchRef} />
        <RangePicker filters={filters} onChange={onChange} />
        <select
          className={styles.select}
          aria-label="Status"
          value={filters.status ?? ""}
          onChange={(event) => {
            const value = event.target.value;
            onChange({ ...filters, status: value === "ok" || value === "error" ? value : undefined });
          }}
        >
          <option value="">Any status</option>
          <option value="ok">OK</option>
          <option value="error">Errors</option>
        </select>
        <select
          className={styles.select}
          aria-label="Model"
          value={filters.model ?? ""}
          onChange={(event) => onChange({ ...filters, model: event.target.value || undefined })}
        >
          <option value="">Any model</option>
          {modelOptions.map((model) => (
            <option key={model} value={model}>
              {model}
            </option>
          ))}
        </select>
        <div className={styles.end}>
          <button
            type="button"
            className={styles.live}
            aria-pressed={live}
            data-state={live ? (liveFailed ? "failed" : "on") : "off"}
            onClick={() => onLiveChange(!live)}
            title={liveFailed ? "Pulse could not be reached; still trying" : live ? "New traces appear as they arrive" : "Updates paused"}
          >
            <span className={styles.liveDot} aria-hidden="true" />
            Live
          </button>
          <Button size="sm" onClick={onRefresh} busy={refreshing}>
            Refresh
          </Button>
        </div>
      </div>
      <Chips filters={filters} onChange={onChange} />
    </div>
  );
}
