/**
 * Alerts in the dashboard (docs/decisions/0028): the rule form read with the
 * API's own checks, the condition in the words the webhooks use, the line that
 * sums up the rules, a rule's last 30 days as dots, and what became of each
 * webhook delivery.
 */
import type {
  AlertComparison,
  AlertDelivery,
  AlertDeliveryKind,
  AlertEvent,
  AlertMetric,
  AlertRule,
  AlertRuleInput,
  AlertsResponse,
} from "./api/types";

export const MAX_NAME_LENGTH = 80;
export const MIN_WINDOW_MINUTES = 1;
export const MAX_WINDOW_MINUTES = 1440;
export const MAX_URL_LENGTH = 2048;
/** Error rate and p95 latency have no value with fewer calls in the window. */
export const MIN_CALLS_FOR_RATES = 10;
export const TESTS_PER_HOUR = 5;
export const HISTORY_DAYS = 30;
export const VERIFY_DOCS = "https://github.com/Heek1/pulse/blob/main/docs/api/dashboard.md#webhooks";

const MINUTE_MS = 60_000;
const HOUR_MS = 60 * MINUTE_MS;
const DAY_MS = 24 * HOUR_MS;

interface MetricText {
  /** As a choice in the form. */
  label: string;
  /** In a sentence, as the webhooks write it: "error rate above 8%". */
  noun: string;
  /** After the threshold field's label. */
  unit: string;
  max: number;
  decimals: number;
  hint: string;
}

export const METRIC_TEXT: Readonly<Record<AlertMetric, MetricText>> = {
  error_rate: {
    label: "Error rate",
    noun: "error rate",
    unit: "%",
    max: 100,
    decimals: 2,
    hint: `The share of model calls that failed. With fewer than ${MIN_CALLS_FOR_RATES} calls in the window there is no rate, and the rule does not fire.`,
  },
  p95_latency: {
    label: "p95 latency",
    noun: "p95 latency",
    unit: "ms",
    max: 3_600_000,
    decimals: 2,
    hint: `How long the slowest 5% of model calls took. With fewer than ${MIN_CALLS_FOR_RATES} calls in the window there is no value, and the rule does not fire.`,
  },
  cost: {
    label: "Cost",
    noun: "cost",
    unit: "US$",
    max: 1_000_000,
    decimals: 2,
    hint: "What the window's model calls cost, for the models Pulse can price.",
  },
  calls: {
    label: "Calls",
    noun: "calls",
    unit: "calls",
    max: 100_000_000,
    decimals: 0,
    hint: "Model calls in the window. Below 1 means no traffic at all.",
  },
};

export const COMPARISON_TEXT: Readonly<Record<AlertComparison, string>> = { above: "Above", below: "Below" };

/** The windows the form offers; a rule saved with another one keeps it. */
export const WINDOW_CHOICES: readonly number[] = [1, 5, 10, 15, 30, 60, 120, 360, 720, 1440];

// --- Words ------------------------------------------------------------------------------

const plain = (digits: number) => new Intl.NumberFormat("en-US", { maximumFractionDigits: digits, useGrouping: false });
const grouped = (min: number, max: number) => new Intl.NumberFormat("en-US", { minimumFractionDigits: min, maximumFractionDigits: max });

/** A value in its metric's unit, exactly as the webhooks write it: "4.2%", "$5.00", "1,250 ms", "42 calls". */
export function formatAlertValue(metric: AlertMetric, value: number): string {
  switch (metric) {
    case "error_rate":
      return `${plain(2).format(value)}%`;
    case "cost":
      return `$${grouped(2, 4).format(value)}`;
    case "p95_latency":
      return `${grouped(0, 0).format(value)} ms`;
    case "calls":
      return `${grouped(0, 0).format(value)} ${value === 1 ? "call" : "calls"}`;
  }
}

/** "the last 10 minutes", "the last hour", "the last 6 hours", "the last day". */
export function windowText(minutes: number): string {
  if (minutes === 1) {
    return "the last minute";
  }

  if (minutes === 60) {
    return "the last hour";
  }

  if (minutes === 1440) {
    return "the last day";
  }

  return minutes % 60 === 0 ? `the last ${minutes / 60} hours` : `the last ${minutes} minutes`;
}

/** A window as the form's choice: "10 minutes", "1 hour", "1 day". */
export function windowChoice(minutes: number): string {
  if (minutes === 1440) {
    return "1 day";
  }

  if (minutes % 60 === 0) {
    return minutes === 60 ? "1 hour" : `${minutes / 60} hours`;
  }

  return minutes === 1 ? "1 minute" : `${minutes} minutes`;
}

type Condition = Pick<AlertRule, "metric" | "comparison" | "threshold" | "windowMinutes">;

/** "error rate above 8% over the last 10 minutes", the words of the webhook's text. */
export function conditionText(rule: Condition): string {
  return `${METRIC_TEXT[rule.metric].noun} ${rule.comparison} ${formatAlertValue(rule.metric, rule.threshold)} over ${windowText(rule.windowMinutes)}`;
}

/** A stretch of time in round words: "less than a minute", "12 min", "1 h 5 min", "3 d 4 h". */
export function spanText(ms: number): string {
  if (ms < MINUTE_MS) {
    return "less than a minute";
  }

  if (ms < HOUR_MS) {
    return `${Math.floor(ms / MINUTE_MS)} min`;
  }

  if (ms < DAY_MS) {
    const minutes = Math.floor((ms % HOUR_MS) / MINUTE_MS);
    return `${Math.floor(ms / HOUR_MS)} h${minutes === 0 ? "" : ` ${minutes} min`}`;
  }

  const hours = Math.floor((ms % DAY_MS) / HOUR_MS);
  return `${Math.floor(ms / DAY_MS)} d${hours === 0 ? "" : ` ${hours} h`}`;
}

// --- The headline -------------------------------------------------------------------------

export interface AlertsHeadline {
  tone: "live" | "error" | "idle";
  title: string;
  detail: string;
}

/** Where the project's rules stand, in a line and a sentence. */
export function alertsHeadline(data: AlertsResponse, now: number): AlertsHeadline {
  const on = data.rules.filter((rule) => rule.enabled);
  if (data.rules.length === 0) {
    return {
      tone: "idle",
      title: "No alert rules yet",
      detail:
        "A rule watches a number of this project's model calls and calls your webhook when it crosses the line you set, and again when it is back.",
    };
  }

  const firing = on.filter((rule) => rule.state === "firing");
  if (firing.length === 1) {
    const rule = firing[0]!;
    const value = rule.lastValue === null ? "" : `, now ${formatAlertValue(rule.metric, rule.lastValue)}`;
    return {
      tone: "error",
      title: `${rule.name} is firing`,
      detail: `For ${spanText(now - Date.parse(rule.stateSince))}: ${conditionText(rule)}${value}.`,
    };
  }

  if (firing.length > 1) {
    const names = firing.map((rule) => `${rule.name} for ${spanText(now - Date.parse(rule.stateSince))}`);
    return { tone: "error", title: `${firing.length} rules are firing`, detail: `${listText(names)}.` };
  }

  if (on.length === 0) {
    return { tone: "idle", title: "Every rule is off", detail: "Nothing is watched until a rule is turned on again." };
  }

  const latest = data.events.reduce<AlertEvent | null>((a, b) => (a === null || b.firedAt > a.firedAt ? b : a), null);
  const lastRule = latest === null ? undefined : data.rules.find((rule) => rule.id === latest.ruleId);
  const last =
    latest === null || lastRule === undefined
      ? `None has fired in the last ${HISTORY_DAYS} days.`
      : `${lastRule.name} last fired ${spanText(now - Date.parse(latest.firedAt))} ago.`;
  return {
    tone: "live",
    title: on.length === 1 ? "The rule that is on is quiet" : `${on.length} rules on, none firing`,
    detail: `Pulse checks them every 30 seconds. ${last}`,
  };
}

/** "a", "a and b", "a, b and c". */
export function listText(items: readonly string[]): string {
  return items.length <= 1 ? (items[0] ?? "") : `${items.slice(0, -1).join(", ")} and ${items.at(-1)!}`;
}

// --- The last 30 days ---------------------------------------------------------------------

export interface AlertDay {
  /** Midnight UTC. */
  start: number;
  /** Firings that began this day. */
  fires: number;
  /** Minutes the rule was firing this day. */
  minutes: number;
  /** 0 quiet, 1 under 15 minutes, 2 under an hour, 3 an hour or more. */
  level: 0 | 1 | 2 | 3;
}

/** A rule's last `days` UTC days, oldest first, today last. */
export function alertDays(events: readonly AlertEvent[], ruleId: string, now: number, days = HISTORY_DAYS): AlertDay[] {
  const today = Math.floor(now / DAY_MS) * DAY_MS;
  const first = today - (days - 1) * DAY_MS;
  const result = Array.from({ length: days }, (_, i) => ({ start: first + i * DAY_MS, fires: 0, ms: 0 }));
  for (const event of events) {
    if (event.ruleId !== ruleId) {
      continue;
    }

    const fired = Date.parse(event.firedAt);
    const resolved = event.resolvedAt === null ? now : Date.parse(event.resolvedAt);
    for (const day of result) {
      const overlap = Math.min(resolved, day.start + DAY_MS) - Math.max(fired, day.start);
      if (overlap > 0) {
        day.ms += overlap;
      }

      if (fired >= day.start && fired < day.start + DAY_MS) {
        day.fires += 1;
      }
    }
  }

  return result.map(({ start, fires, ms }) => {
    const minutes = ms === 0 ? 0 : Math.max(1, Math.round(ms / MINUTE_MS));
    const level = minutes === 0 ? 0 : minutes < 15 ? 1 : minutes < 60 ? 2 : 3;
    return { start, fires, minutes, level };
  });
}

/** "Fired 24 times, on 22 of the last 30 days." */
export function daysSummary(days: readonly AlertDay[]): string {
  const fires = days.reduce((sum, day) => sum + day.fires, 0);
  const active = days.filter((day) => day.minutes > 0).length;
  if (active === 0) {
    return `Quiet for the last ${days.length} days.`;
  }

  const times = fires === 1 ? "once" : `${fires} times`;
  return `Fired ${times}, on ${active} of the last ${days.length} days.`;
}

// --- Deliveries ---------------------------------------------------------------------------

export const KIND_LABEL: Readonly<Record<AlertDeliveryKind, string>> = { firing: "Fired", resolved: "Resolved", test: "Test" };

/** What went wrong with the last attempt, in words. */
export function deliveryErrorText(code: string, statusCode: number | null): string {
  switch (code) {
    case "invalid_url":
      return "The webhook URL is no longer accepted";
    case "blocked_address":
      return "The host resolved to an address webhooks may not reach";
    case "dns":
      return "The host name did not resolve";
    case "connect":
      return "The receiver could not be reached";
    case "tls":
      return "The TLS handshake failed";
    case "timeout":
      return "No answer within 10 seconds";
    case "redirect":
      return `The receiver redirected${statusCode === null ? "" : ` (${statusCode})`}, and redirects are not followed`;
    case "http_status":
      return statusCode === null ? "The receiver answered with an error" : `The receiver answered ${statusCode}`;
    case "secret":
      return "The signing secret could not be read; make a new one";
    default:
      return code;
  }
}

export interface DeliveryOutcome {
  tone: "live" | "warn" | "error" | "neutral";
  label: string;
  detail: string;
}

/** A delivery's result: the badge and the sentence beside it. */
export function deliveryOutcome(delivery: AlertDelivery, now: number): DeliveryOutcome {
  const attempts = delivery.attempts === 1 ? "the first attempt" : `attempt ${delivery.attempts}`;
  const error = delivery.lastError === null ? null : deliveryErrorText(delivery.lastError, delivery.lastStatusCode);
  switch (delivery.status) {
    case "delivered":
      return {
        tone: "live",
        label: "Delivered",
        detail: `${delivery.lastStatusCode ?? "2xx"} on ${attempts}`,
      };
    case "failed":
      return { tone: "error", label: "Failed", detail: `${error ?? "Gave up"}; gave up after ${delivery.attempts} attempts` };
    case "pending": {
      if (delivery.attempts === 0) {
        return { tone: "neutral", label: "Queued", detail: "Sent within a few seconds" };
      }

      const next = delivery.nextAttemptAt === null ? null : Date.parse(delivery.nextAttemptAt) - now;
      const when = next === null ? "" : next <= 0 ? "; trying again now" : `; trying again in ${spanText(next)}`;
      return { tone: "warn", label: "Retrying", detail: `${error ?? "The last attempt failed"}${when}` };
    }
  }
}

// --- The form -----------------------------------------------------------------------------

export interface AlertForm {
  name: string;
  metric: AlertMetric;
  comparison: AlertComparison;
  threshold: string;
  window: string;
  webhookUrl: string;
  enabled: boolean;
}

export interface AlertFormErrors {
  name?: string;
  threshold?: string;
  windowMinutes?: string;
  webhookUrl?: string;
}

/** The form for a rule, or for a new one: error rate above 5% over 10 minutes. */
export function alertFormOf(rule: AlertRule | null): AlertForm {
  return {
    name: rule?.name ?? "",
    metric: rule?.metric ?? "error_rate",
    comparison: rule?.comparison ?? "above",
    threshold: rule === null ? "5" : String(rule.threshold),
    window: String(rule?.windowMinutes ?? 10),
    webhookUrl: rule?.webhookUrl ?? "",
    enabled: rule?.enabled ?? true,
  };
}

const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;

export function nameProblem(name: string): string | undefined {
  return name.trim() === "" || name.trim().length > MAX_NAME_LENGTH || CONTROL.test(name)
    ? `A name of 1 to ${MAX_NAME_LENGTH} characters.`
    : undefined;
}

export type ParsedThreshold = { ok: true; value: number } | { ok: false; error: string };

/** A threshold in the metric's unit: "8", "2.5", "$1,200", "1500 ms". */
export function parseThreshold(metric: AlertMetric, text: string): ParsedThreshold {
  const spec = METRIC_TEXT[metric];
  const bare = text
    .trim()
    .replace(/^\$\s*/, "")
    .replace(/\s*(%|ms|calls?)$/i, "")
    .replace(/[,\s_]/g, "");
  if (!/^\d+(\.\d+)?$/.test(bare) && !/^\.\d+$/.test(bare)) {
    return { ok: false, error: spec.decimals === 0 ? "A whole number of calls, such as 1." : "A number, such as 5 or 2.5." };
  }

  const value = Number(bare);
  if (value > spec.max) {
    return { ok: false, error: `From 0 to ${formatAlertValue(metric, spec.max)}.` };
  }

  const decimals = bare.includes(".") ? bare.length - bare.indexOf(".") - 1 : 0;
  if (decimals > spec.decimals && Math.round(value * 10 ** spec.decimals) / 10 ** spec.decimals !== value) {
    return { ok: false, error: spec.decimals === 0 ? "A whole number of calls." : "At most two decimals." };
  }

  return { ok: true, value };
}

/**
 * What is wrong with a webhook URL, as far as the browser can tell. The API
 * also refuses private, local and reserved addresses written in the URL.
 */
export function webhookUrlProblem(text: string): string | undefined {
  const value = text.trim();
  if (value === "") {
    return "A webhook URL is required.";
  }

  if (value.length > MAX_URL_LENGTH) {
    return `At most ${MAX_URL_LENGTH.toLocaleString("en-US")} characters.`;
  }

  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return "Not a URL, such as https://hooks.example.com/pulse.";
  }

  if (url.hostname === "") {
    return "Not a URL, such as https://hooks.example.com/pulse.";
  }

  if (url.protocol !== "https:") {
    return "Webhooks are sent over https:// only.";
  }

  if (url.username !== "" || url.password !== "") {
    return "No user name or password in the URL; receivers check the signature instead.";
  }

  if (value.includes("#")) {
    return "No #fragment: it is never sent.";
  }

  return undefined;
}

/** The form checked as the API checks it: the input to send, or what to fix. */
export function readAlertForm(form: AlertForm): { input: AlertRuleInput | null; errors: AlertFormErrors } {
  const errors: AlertFormErrors = {};
  errors.name = nameProblem(form.name);
  const threshold = parseThreshold(form.metric, form.threshold);
  if (!threshold.ok) {
    errors.threshold = threshold.error;
  }

  const window = Number(form.window);
  if (!Number.isInteger(window) || window < MIN_WINDOW_MINUTES || window > MAX_WINDOW_MINUTES) {
    errors.windowMinutes = `From ${MIN_WINDOW_MINUTES} to ${MAX_WINDOW_MINUTES.toLocaleString("en-US")} minutes.`;
  }

  errors.webhookUrl = webhookUrlProblem(form.webhookUrl);
  const clean = Object.fromEntries(Object.entries(errors).filter(([, value]) => value !== undefined)) as AlertFormErrors;
  if (Object.keys(clean).length > 0 || !threshold.ok) {
    return { input: null, errors: clean };
  }

  return {
    input: {
      name: form.name.trim(),
      metric: form.metric,
      comparison: form.comparison,
      threshold: threshold.value,
      windowMinutes: window,
      webhookUrl: form.webhookUrl.trim(),
      enabled: form.enabled,
    },
    errors: {},
  };
}

/** True when saving the input would change nothing. */
export function sameAlert(input: AlertRuleInput, rule: AlertRule | null): boolean {
  return (
    rule !== null &&
    input.name === rule.name &&
    input.metric === rule.metric &&
    input.comparison === rule.comparison &&
    input.threshold === rule.threshold &&
    input.windowMinutes === rule.windowMinutes &&
    input.webhookUrl === rule.webhookUrl &&
    input.enabled === rule.enabled
  );
}

/** The rule's settings as an input, with `enabled` set: what turning it on or off sends. */
export function toggled(rule: AlertRule, enabled: boolean): AlertRuleInput | null {
  if (rule.webhookUrl === null) {
    return null;
  }

  return {
    name: rule.name,
    metric: rule.metric,
    comparison: rule.comparison,
    threshold: rule.threshold,
    windowMinutes: rule.windowMinutes,
    webhookUrl: rule.webhookUrl,
    enabled,
  };
}
