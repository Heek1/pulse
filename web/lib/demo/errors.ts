/**
 * The demo's errors, grouped as the API groups them (docs/decisions/0055):
 * failures of one step with one message are the same error, counted where they
 * started.
 */
import type { ErrorGroup, ErrorSort, SpanKind } from "../api/types";
import { DAY_MS, hash, MINUTE_MS, releaseOn, spanIdOf, traceIdOf, type TracePlan } from "./simulator";

/** A step that failed on its own, small enough to keep a month of them. */
export interface Failure {
  /** When the step started. */
  at: number;
  errorId: string;
  minute: number;
  index: number;
  step: number;
  userRef: string;
  model: string | null;
}

const TREND_PARTS = 24;
const MAX_MODELS = 5;

const ids = new Map<string, string>();

/**
 * What a failure is recognised by. The demo's messages vary only in record
 * numbers; the API's own reading takes out much more.
 */
export function errorIdOf(kind: SpanKind, name: string, message: string | null): string {
  const pattern = `${kind}\n${name}\n${(message ?? "").toLowerCase().replace(/\d{4,}/g, "#")}`;
  let id = ids.get(pattern);
  if (id === undefined) {
    const parts = [1, 2, 3, 4].map((seed) => {
      let h = seed;
      for (let i = 0; i < pattern.length; i++) {
        h = hash(h, pattern.charCodeAt(i), 55);
      }

      return h.toString(16).padStart(8, "0");
    });
    id = parts.join("");
    ids.set(pattern, id);
  }

  return id;
}

/** Whether a step failed because one inside it did, as an exception marks every step on its way up. */
function explained(plan: TracePlan, index: number): boolean {
  return plan.steps.some((step) => step.parent === index && step.status === "error");
}

/** The error a step of a trace is one of; null when it did not fail, or not on its own. */
export function stepErrorId(plan: TracePlan, index: number): string | null {
  const step = plan.steps[index]!;
  return step.status !== "error" || explained(plan, index) ? null : errorIdOf(step.kind, step.name, step.errorMessage);
}

export function failuresOf(plan: TracePlan): Failure[] {
  const failures: Failure[] = [];
  for (const [index, step] of plan.steps.entries()) {
    const errorId = stepErrorId(plan, index);
    if (errorId !== null) {
      failures.push({
        at: plan.startMs + step.offsetMs,
        errorId,
        minute: plan.minute,
        index: plan.index,
        step: index,
        userRef: plan.userRef,
        model: step.model,
      });
    }
  }

  return failures;
}

/**
 * Where to start looking for an error's first time. An error a release brought
 * cannot be older than the release; the others are as old as the demo.
 */
export function searchFrom(name: string, message: string | null, oldest: number, now: number): number {
  const field = /has no field "(\w+)"/.exec(message ?? "")?.[1];
  for (let day = Math.floor(oldest / DAY_MS); field !== undefined && day * DAY_MS < now; day++) {
    const release = releaseOn(day);
    if (release.step === name && release.field === field) {
      return Math.max(oldest, release.startMinute * MINUTE_MS);
    }
  }

  return oldest;
}

const distinct = <T>(values: Iterable<T>) => new Set(values).size;

/** The numbers of failures as the list and its totals count them. */
export function countsOf(failures: readonly Failure[]): { errors: number; traces: number; users: number } {
  return {
    errors: failures.length,
    traces: distinct(failures.map((f) => `${f.minute}.${f.index}`)),
    users: distinct(failures.map((f) => f.userRef)),
  };
}

/** Newest first, as the API orders them. */
export function newestFailure(a: Failure, b: Failure): number {
  return b.at - a.at || b.minute - a.minute || b.index - a.index || b.step - a.step;
}

/** One error from its failures in the window, `failures` not empty; `planOf` finds the trace of one. */
export function groupOf(
  failures: readonly Failure[],
  window: { from: number; to: number },
  firstSeen: number,
  knowsNew: boolean,
  planOf: (failure: Failure) => TracePlan,
): ErrorGroup {
  const latest = [...failures].sort(newestFailure)[0]!;
  const plan = planOf(latest);
  const step = plan.steps[latest.step]!;
  const trend = Array.from({ length: TREND_PARTS }, () => 0);
  for (const failure of failures) {
    const part = Math.floor(((failure.at - window.from) / (window.to - window.from)) * TREND_PARTS);
    trend[Math.min(part, TREND_PARTS - 1)]! += 1;
  }

  const models = [...new Set(failures.flatMap((f) => (f.model === null ? [] : [f.model])))].sort();
  const iso = (ms: number) => new Date(ms).toISOString();
  return {
    id: latest.errorId,
    kind: step.kind,
    name: step.name,
    message: step.errorMessage,
    ...countsOf(failures),
    firstSeenAt: iso(firstSeen),
    lastSeenAt: iso(latest.at),
    isNew: knowsNew ? firstSeen >= window.from : null,
    models: models.slice(0, MAX_MODELS),
    trend,
    latest: { traceId: traceIdOf(plan), spanId: spanIdOf(plan, latest.step), startedAt: iso(latest.at) },
  };
}

/** The orders of the list; ties go by the other numbers, then by id. */
export const ERROR_ORDERS: Record<ErrorSort, (a: ErrorGroup, b: ErrorGroup) => number> = {
  frequent: (a, b) => b.errors - a.errors || byTime(a.lastSeenAt, b.lastSeenAt) || byId(a, b),
  newest: (a, b) => byTime(a.firstSeenAt, b.firstSeenAt) || b.errors - a.errors || byId(a, b),
  recent: (a, b) => byTime(a.lastSeenAt, b.lastSeenAt) || b.errors - a.errors || byId(a, b),
};

const byTime = (a: string, b: string) => Date.parse(b) - Date.parse(a);
const byId = (a: ErrorGroup, b: ErrorGroup) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0);
