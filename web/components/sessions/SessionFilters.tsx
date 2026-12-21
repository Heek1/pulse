"use client";

import { useState, type FormEvent } from "react";
import styles from "@/components/traces/TraceFilters.module.css";
import { Button } from "@/components/ui/Button";
import { RangePicker, Select } from "@/components/ui/Controls";
import { MAX_REF, SESSION_SORTS, type SessionsView } from "@/lib/sessions";

interface SessionFiltersProps {
  view: SessionsView;
  onChange: (view: SessionsView) => void;
  refreshing: boolean;
  onRefresh: () => void;
}

/** A user ref matches exactly, so it is applied with Enter rather than while it is typed. */
function UserSearch({ view, onChange }: Pick<SessionFiltersProps, "view" | "onChange">) {
  const [draft, setDraft] = useState(view.user ?? "");
  const [seen, setSeen] = useState(view.user);

  // The user changed from outside (a user in the list, the back button): show it.
  if (seen !== view.user) {
    setSeen(view.user);
    setDraft(view.user ?? "");
  }

  const apply = (value: string) => {
    const user = value.trim() || undefined;
    if (user !== view.user) {
      onChange({ ...view, user });
    }
  };

  return (
    <form
      className={styles.search}
      role="search"
      onSubmit={(event: FormEvent) => {
        event.preventDefault();
        apply(draft);
      }}
    >
      <svg className={styles.searchIcon} viewBox="0 0 16 16" aria-hidden="true" focusable="false">
        <circle cx="7" cy="7" r="4.5" fill="none" stroke="currentColor" strokeWidth="1.5" />
        <path d="m10.5 10.5 3 3" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
      </svg>
      <input
        type="search"
        className={styles.searchInput}
        aria-label="Only this user's sessions"
        placeholder="User, exactly"
        value={draft}
        maxLength={MAX_REF}
        enterKeyHint="search"
        onChange={(event) => {
          setDraft(event.target.value);
          if (event.target.value === "") {
            apply("");
          }
        }}
      />
    </form>
  );
}

export function SessionFilters({ view, onChange, refreshing, onRefresh }: SessionFiltersProps) {
  return (
    <div className={styles.bar}>
      <div className={styles.row}>
        <UserSearch view={view} onChange={onChange} />
        <RangePicker value={view.range} onChange={(range) => onChange({ ...view, range })} />
        <Select
          className={styles.grow}
          aria-label="Status"
          value={view.status ?? ""}
          onChange={(event) => {
            const value = event.target.value;
            onChange({ ...view, status: value === "ok" || value === "error" ? value : undefined });
          }}
        >
          <option value="">Any status</option>
          <option value="error">With a failure</option>
          <option value="ok">Without failures</option>
        </Select>
        <Select
          className={styles.grow}
          aria-label="Order"
          value={view.sort}
          onChange={(event) => onChange({ ...view, sort: SESSION_SORTS.find((s) => s.value === event.target.value)?.value ?? "recent" })}
        >
          {SESSION_SORTS.map((sort) => (
            <option key={sort.value} value={sort.value}>
              {sort.label}
            </option>
          ))}
        </Select>
        <div className={styles.end}>
          <Button size="sm" onClick={onRefresh} busy={refreshing}>
            Refresh
          </Button>
        </div>
      </div>
    </div>
  );
}
