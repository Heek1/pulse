/**
 * The demo project's alert rules, and what they did: the rules are evaluated
 * on the simulated traffic the way the workers evaluate them on real traffic
 * (docs/decisions/0028), around the simulator's two incidents a day. Away from
 * the incidents the thresholds sit well clear of the traffic's everyday
 * numbers, so the minutes in between are taken to be quiet and are not scanned.
 */
import type { AlertDelivery, AlertEvent, AlertMetric, AlertRule, AlertsResponse } from "../api/types";
import { DAY_MS, hash, incidentsOn, MINUTE_MS } from "./simulator";

/** A rule's settings; where it stands comes from the evaluation. */
export type DemoRule = Omit<AlertRule, "state" | "stateSince" | "lastValue" | "evaluatedAt">;

export const MAX_RULES = 20;
const HISTORY_MS = 30 * DAY_MS;
const MAX_EVENTS = 100;
const MAX_DELIVERIES = 100;
/** How far around an incident the rules are evaluated, in minutes: longer than any window. */
const MARGIN = 20;
/** The workers evaluate every 30 seconds. */
const EVALUATE_MS = 30_000;

export const DEMO_RULES: readonly DemoRule[] = [
  {
    id: "demo-alert-errors",
    name: "Model errors",
    metric: "error_rate",
    comparison: "above",
    threshold: 8,
    windowMinutes: 10,
    webhookUrl: "https://hooks.example.com/pulse/support-alerts",
    webhookHost: "hooks.example.com",
    enabled: true,
    createdAt: "2026-10-09T10:12:00.000Z",
    updatedAt: "2026-10-09T10:12:00.000Z",
  },
  {
    id: "demo-alert-latency",
    name: "Slow answers",
    metric: "p95_latency",
    comparison: "above",
    threshold: 12_000,
    windowMinutes: 15,
    webhookUrl: "https://oncall.example.org/hooks/pulse",
    webhookHost: "oncall.example.org",
    enabled: true,
    createdAt: "2026-10-09T10:20:00.000Z",
    updatedAt: "2026-10-09T10:20:00.000Z",
  },
  {
    id: "demo-alert-traffic",
    name: "No traffic",
    metric: "calls",
    comparison: "below",
    threshold: 1,
    windowMinutes: 10,
    webhookUrl: "https://hooks.example.com/pulse/support-alerts",
    webhookHost: "hooks.example.com",
    enabled: true,
    createdAt: "2026-10-21T08:30:00.000Z",
    updatedAt: "2026-10-21T08:30:00.000Z",
  },
  {
    id: "demo-alert-spend",
    name: "Hourly spend",
    metric: "cost",
    comparison: "above",
    threshold: 9,
    windowMinutes: 60,
    webhookUrl: "https://hooks.example.com/pulse/finance",
    webhookHost: "hooks.example.com",
    enabled: false,
    createdAt: "2026-11-20T10:12:00.000Z",
    // Turned off once Budget Guard took over the spend (its audit entry is in ./audit.ts).
    updatedAt: "2026-11-24T16:05:00.000Z",
  },
];

/** The longest window of a rule that is on: the minutes the current values need. */
export const LONGEST_WINDOW = Math.max(...DEMO_RULES.filter((rule) => rule.enabled).map((rule) => rule.windowMinutes));

/** A metric over the whole minutes [first, last], or null with too little data for it. */
export type WindowValue = (metric: AlertMetric, first: number, last: number) => number | null;

/** Minutes [from, to], both included. */
export interface MinuteRange {
  from: number;
  to: number;
}

/** The minutes around the incidents of a UTC day (counted from the epoch), merged where they meet. */
export function incidentRanges(day: number): MinuteRange[] {
  const ranges = incidentsOn(day)
    .map((incident) => ({ from: incident.startMinute - MARGIN, to: incident.endMinute + MARGIN }))
    .sort((a, b) => a.from - b.from);
  const merged: MinuteRange[] = [];
  for (const range of ranges) {
    const last = merged.at(-1);
    if (last !== undefined && range.from <= last.to + 1) {
      last.to = Math.max(last.to, range.to);
    } else {
      merged.push({ ...range });
    }
  }

  return merged;
}

const iso = (ms: number) => new Date(ms).toISOString();

/** When the evaluation of a minute's window took place: the end of the minute, or the last round of the current one. */
function evaluatedAt(minute: number, now: number): number {
  return Math.min((minute + 1) * MINUTE_MS, Math.floor(now / EVALUATE_MS) * EVALUATE_MS);
}

function breaches(rule: DemoRule, value: number | null): boolean {
  return value !== null && (rule.comparison === "above" ? value > rule.threshold : value < rule.threshold);
}

/**
 * The firings of the rules that are on, within a range: each minute's window
 * is evaluated in turn, as the workers would, and the rule starts the range
 * quiet. A rule still firing when the range reaches now stays open.
 */
export function evaluateRange(range: MinuteRange, valueAt: WindowValue, now: number): AlertEvent[] {
  const nowMinute = Math.floor(now / MINUTE_MS);
  const last = Math.min(range.to, nowMinute);
  const events: AlertEvent[] = [];
  for (const rule of DEMO_RULES) {
    if (!rule.enabled) {
      continue;
    }

    let open: { at: number; value: number } | null = null;
    let lastValue: number | null = null;
    for (let minute = range.from; minute <= last; minute++) {
      const value = valueAt(rule.metric, minute - rule.windowMinutes + 1, minute);
      lastValue = value;
      const breaching = breaches(rule, value);
      if (open === null && breaching) {
        open = { at: evaluatedAt(minute, now), value: value! };
      } else if (open !== null && !breaching) {
        events.push(eventOf(rule, open, evaluatedAt(minute, now), value));
        open = null;
      }
    }

    if (open !== null) {
      // Still firing: open while the range runs into now, closed at its end otherwise.
      events.push(eventOf(rule, open, last >= nowMinute ? null : evaluatedAt(last + 1, now), lastValue));
    }
  }

  return events;
}

function eventOf(rule: DemoRule, fired: { at: number; value: number }, resolvedAt: number | null, value: number | null): AlertEvent {
  return {
    id: `${rule.id}-${Math.floor(fired.at / MINUTE_MS)}`,
    ruleId: rule.id,
    firedAt: iso(fired.at),
    firedValue: fired.value,
    resolvedAt: resolvedAt === null ? null : iso(resolvedAt),
    resolvedValue: resolvedAt === null ? null : value,
  };
}

/** The days (counted from the epoch) whose incidents can have firings in the event history. */
export function historyDays(now: number): number[] {
  const first = Math.floor((now - HISTORY_MS) / DAY_MS) - 1;
  const today = Math.floor(now / DAY_MS);
  return Array.from({ length: today - first + 1 }, (_, i) => first + i);
}

/** True once nothing about a day's firings can change. */
export function dayIsFinal(day: number, now: number): boolean {
  const ranges = incidentRanges(day);
  const end = ranges.length === 0 ? (day + 1) * 1440 : Math.max(...ranges.map((range) => range.to));
  return (end + MARGIN) * MINUTE_MS <= now;
}

/**
 * The webhook requests of an event: the firing and the resolution, each
 * answered at once, now and then on a second attempt after a 503, and rarely
 * not at all until the sender gave up.
 */
function deliveriesOf(event: AlertEvent, now: number): AlertDelivery[] {
  const result: AlertDelivery[] = [];
  const sent: [AlertDelivery["kind"], string | null][] = [
    ["firing", event.firedAt],
    ["resolved", event.resolvedAt],
  ];
  for (const [kind, at] of sent) {
    if (at === null) {
      continue;
    }

    const created = Date.parse(at);
    const roll = hash(created / 1000, kind === "firing" ? 1 : 2, 0xa1e) % 40;
    const answered = created + 300 + (roll % 7) * 110;
    const base = { id: `${event.id}-${kind}`, ruleId: event.ruleId, eventId: event.id, kind, createdAt: at };
    if (answered > now) {
      result.push({ ...base, status: "pending", attempts: 0, lastAttemptAt: null, nextAttemptAt: at, lastStatusCode: null, lastError: null });
    } else if (roll === 0 && created + 3 * 60 * MINUTE_MS <= now) {
      // The receiver was down for longer than the retries: 30 s, 2, 10 and 30 min, then 2 h.
      const lastAttempt = created + (30 + 120 + 600 + 1800 + 7200) * 1000 + 200;
      result.push({
        ...base,
        status: "failed",
        attempts: 6,
        lastAttemptAt: iso(lastAttempt),
        nextAttemptAt: null,
        lastStatusCode: 503,
        lastError: "http_status",
      });
    } else if (roll < 5 && answered + 30_000 <= now) {
      result.push({
        ...base,
        status: "delivered",
        attempts: 2,
        lastAttemptAt: iso(answered + 30_000),
        nextAttemptAt: null,
        lastStatusCode: 200,
        lastError: null,
      });
    } else {
      result.push({
        ...base,
        status: "delivered",
        attempts: 1,
        lastAttemptAt: iso(answered),
        nextAttemptAt: null,
        lastStatusCode: 200,
        lastError: null,
      });
    }
  }

  return result;
}

/**
 * The answer of GET /alerts: the rules with where they stand now, the events
 * of the last 30 days and any still firing, and the latest deliveries.
 */
export function demoAlerts(events: readonly AlertEvent[], current: (rule: DemoRule) => number | null, now: number): AlertsResponse {
  const since = now - HISTORY_MS;
  const shown = events
    .filter((event) => event.resolvedAt === null || Date.parse(event.firedAt) >= since)
    .sort((a, b) => (a.firedAt < b.firedAt ? 1 : a.firedAt > b.firedAt ? -1 : 0))
    .slice(0, MAX_EVENTS);
  const evaluated = Math.floor(now / EVALUATE_MS) * EVALUATE_MS;
  const rules: AlertRule[] = DEMO_RULES.map((rule) => {
    if (!rule.enabled) {
      return { ...rule, state: "ok", stateSince: rule.updatedAt, lastValue: null, evaluatedAt: null };
    }

    const mine = events.filter((event) => event.ruleId === rule.id);
    const open = mine.find((event) => event.resolvedAt === null);
    const lastResolved = mine.reduce<string | null>(
      (latest, event) => (event.resolvedAt !== null && (latest === null || event.resolvedAt > latest) ? event.resolvedAt : latest),
      null,
    );
    return {
      ...rule,
      state: open === undefined ? "ok" : "firing",
      stateSince: open?.firedAt ?? lastResolved ?? rule.updatedAt,
      lastValue: current(rule),
      evaluatedAt: iso(evaluated),
    };
  });

  const deliveries = events
    .flatMap((event) => deliveriesOf(event, now))
    .sort((a, b) => (a.createdAt < b.createdAt ? 1 : a.createdAt > b.createdAt ? -1 : 0))
    .slice(0, MAX_DELIVERIES);
  return { rules, events: shown, deliveries, maxRules: MAX_RULES };
}
