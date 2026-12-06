import { describe, expect, it } from "vitest";
import type { AlertDelivery, AlertEvent, AlertRule, AlertsResponse } from "./api/types";
import {
  alertDays,
  alertFormOf,
  alertsHeadline,
  conditionText,
  daysSummary,
  deliveryOutcome,
  formatAlertValue,
  parseThreshold,
  readAlertForm,
  sameAlert,
  spanText,
  toggled,
  webhookUrlProblem,
  windowChoice,
  windowText,
} from "./alerts";

const NOW = Date.UTC(2026, 11, 6, 12, 0, 0);
const MINUTE = 60_000;
const iso = (ms: number) => new Date(ms).toISOString();

const RULE: AlertRule = {
  id: "r1",
  name: "Checkout errors",
  metric: "error_rate",
  comparison: "above",
  threshold: 3,
  windowMinutes: 10,
  webhookUrl: "https://hooks.example.com/pulse",
  webhookHost: "hooks.example.com",
  enabled: true,
  state: "ok",
  stateSince: iso(NOW - 3 * 60 * MINUTE),
  lastValue: 0.8,
  evaluatedAt: iso(NOW - 20_000),
  createdAt: "2026-11-01T09:00:00.000Z",
  updatedAt: "2026-11-01T09:00:00.000Z",
};

function event(ruleId: string, firedAt: number, resolvedAt: number | null): AlertEvent {
  return { id: `${ruleId}-${firedAt}`, ruleId, firedAt: iso(firedAt), firedValue: 4, resolvedAt: resolvedAt === null ? null : iso(resolvedAt), resolvedValue: null };
}

function response(rules: AlertRule[], events: AlertEvent[] = []): AlertsResponse {
  return { rules, events, deliveries: [], maxRules: 20 };
}

describe("alert words", () => {
  it("writes values as the webhooks do", () => {
    expect(formatAlertValue("error_rate", 4.2)).toBe("4.2%");
    expect(formatAlertValue("error_rate", 3)).toBe("3%");
    expect(formatAlertValue("error_rate", 12.345)).toBe("12.35%");
    expect(formatAlertValue("cost", 5)).toBe("$5.00");
    expect(formatAlertValue("cost", 1234.5)).toBe("$1,234.50");
    expect(formatAlertValue("cost", 0.12345)).toBe("$0.1235");
    expect(formatAlertValue("p95_latency", 1250.4)).toBe("1,250 ms");
    expect(formatAlertValue("calls", 1)).toBe("1 call");
    expect(formatAlertValue("calls", 4200)).toBe("4,200 calls");
  });

  it("names windows and conditions as the webhooks do", () => {
    expect([1, 10, 60, 120, 90, 1440].map(windowText)).toEqual([
      "the last minute",
      "the last 10 minutes",
      "the last hour",
      "the last 2 hours",
      "the last 90 minutes",
      "the last day",
    ]);
    expect([1, 15, 60, 360, 1440].map(windowChoice)).toEqual(["1 minute", "15 minutes", "1 hour", "6 hours", "1 day"]);
    // The vector of AlertApiTests: "… error rate above 3% over the last 10 minutes."
    expect(conditionText(RULE)).toBe("error rate above 3% over the last 10 minutes");
    expect(conditionText({ metric: "calls", comparison: "below", threshold: 1, windowMinutes: 10 })).toBe(
      "calls below 1 call over the last 10 minutes",
    );
  });

  it("rounds stretches of time down to words", () => {
    expect(spanText(30_000)).toBe("less than a minute");
    expect(spanText(12 * MINUTE + 59_000)).toBe("12 min");
    expect(spanText(60 * MINUTE)).toBe("1 h");
    expect(spanText(65 * MINUTE)).toBe("1 h 5 min");
    expect(spanText(3 * 1440 * MINUTE + 4 * 60 * MINUTE)).toBe("3 d 4 h");
  });
});

describe("the alerts headline", () => {
  it("invites a first rule", () => {
    expect(alertsHeadline(response([]), NOW)).toMatchObject({ tone: "idle", title: "No alert rules yet" });
  });

  it("names a firing rule, how long it has fired and where it stands", () => {
    const firing = { ...RULE, state: "firing" as const, stateSince: iso(NOW - 14 * MINUTE), lastValue: 4.2 };
    expect(alertsHeadline(response([firing, { ...RULE, id: "r2" }]), NOW)).toEqual({
      tone: "error",
      title: "Checkout errors is firing",
      detail: "For 14 min: error rate above 3% over the last 10 minutes, now 4.2%.",
    });

    const other = { ...firing, id: "r3", name: "Slow answers", stateSince: iso(NOW - 2 * MINUTE) };
    expect(alertsHeadline(response([firing, other]), NOW)).toMatchObject({
      title: "2 rules are firing",
      detail: "Checkout errors for 14 min and Slow answers for 2 min.",
    });
  });

  it("reads a firing rule that is off as off", () => {
    const off = { ...RULE, enabled: false, state: "firing" as const };
    expect(alertsHeadline(response([off]), NOW)).toMatchObject({ tone: "idle", title: "Every rule is off" });
  });

  it("says when the quiet rules last fired", () => {
    const rules = [RULE, { ...RULE, id: "r2", name: "Slow answers" }];
    const events = [event("r2", NOW - 125 * MINUTE, NOW - 100 * MINUTE), event("r1", NOW - 3 * 1440 * MINUTE, NOW - 3 * 1440 * MINUTE + MINUTE)];
    expect(alertsHeadline(response(rules, events), NOW)).toEqual({
      tone: "live",
      title: "2 rules on, none firing",
      detail: "Pulse checks them every 30 seconds. Slow answers last fired 2 h 5 min ago.",
    });
    expect(alertsHeadline(response([RULE]), NOW).detail).toBe("Pulse checks them every 30 seconds. None has fired in the last 30 days.");
  });
});

describe("a rule's last 30 days", () => {
  const today = Date.UTC(2026, 11, 6);

  it("counts firings and minutes per UTC day, across midnight and up to now", () => {
    const events = [
      event("r1", today - 1440 * MINUTE + 10 * MINUTE, today - 1440 * MINUTE + 15 * MINUTE), // yesterday, 5 min
      event("r1", today - 20 * MINUTE, today + 40 * MINUTE), // over midnight: 20 + 40 min
      event("r1", today + 11 * 60 * MINUTE, null), // still firing: 60 min to now
      event("r2", today + MINUTE, today + 2 * MINUTE), // another rule
      event("r1", today - 40 * 1440 * MINUTE, today - 40 * 1440 * MINUTE + MINUTE), // too old
    ];
    const days = alertDays(events, "r1", NOW);

    expect(days).toHaveLength(30);
    expect(days.at(-1)).toEqual({ start: today, fires: 1, minutes: 100, level: 3 });
    expect(days.at(-2)).toEqual({ start: today - 1440 * MINUTE, fires: 2, minutes: 25, level: 2 });
    expect(days.slice(0, -2).every((day) => day.minutes === 0 && day.level === 0)).toBe(true);
    expect(daysSummary(days)).toBe("Fired 3 times, on 2 of the last 30 days.");
    expect(daysSummary(alertDays([], "r1", NOW))).toBe("Quiet for the last 30 days.");
    expect(daysSummary(alertDays([event("r1", today + MINUTE, today + 2 * MINUTE)], "r1", NOW))).toBe(
      "Fired once, on 1 of the last 30 days.",
    );
  });
});

describe("delivery outcomes", () => {
  const base: AlertDelivery = {
    id: "d1",
    ruleId: "r1",
    eventId: "e1",
    kind: "firing",
    status: "delivered",
    attempts: 1,
    createdAt: iso(NOW - MINUTE),
    lastAttemptAt: iso(NOW - MINUTE),
    nextAttemptAt: null,
    lastStatusCode: 200,
    lastError: null,
  };

  it("says what became of each delivery", () => {
    expect(deliveryOutcome(base, NOW)).toEqual({ tone: "live", label: "Delivered", detail: "200 on the first attempt" });
    expect(deliveryOutcome({ ...base, attempts: 2, lastStatusCode: 204 }, NOW).detail).toBe("204 on attempt 2");
    expect(deliveryOutcome({ ...base, status: "pending", attempts: 0, lastAttemptAt: null, lastStatusCode: null }, NOW)).toMatchObject({
      label: "Queued",
    });
    expect(
      deliveryOutcome(
        { ...base, status: "pending", attempts: 2, nextAttemptAt: iso(NOW + 2 * MINUTE), lastStatusCode: 503, lastError: "http_status" },
        NOW,
      ),
    ).toEqual({ tone: "warn", label: "Retrying", detail: "The receiver answered 503; trying again in 2 min" });
    expect(
      deliveryOutcome({ ...base, status: "failed", attempts: 6, lastStatusCode: null, lastError: "blocked_address" }, NOW),
    ).toEqual({
      tone: "error",
      label: "Failed",
      detail: "The host resolved to an address webhooks may not reach; gave up after 6 attempts",
    });
    expect(deliveryOutcome({ ...base, status: "failed", attempts: 6, lastStatusCode: 302, lastError: "redirect" }, NOW).detail).toBe(
      "The receiver redirected (302), and redirects are not followed; gave up after 6 attempts",
    );
  });
});

describe("the rule form", () => {
  it("starts from a useful rule, or from the one being changed", () => {
    expect(alertFormOf(null)).toEqual({
      name: "",
      metric: "error_rate",
      comparison: "above",
      threshold: "5",
      window: "10",
      webhookUrl: "",
      enabled: true,
    });
    const form = alertFormOf(RULE);
    expect(form).toMatchObject({ name: "Checkout errors", threshold: "3", window: "10", webhookUrl: RULE.webhookUrl });
    const read = readAlertForm(form);
    expect(read.errors).toEqual({});
    expect(sameAlert(read.input!, RULE)).toBe(true);
    expect(sameAlert({ ...read.input!, threshold: 4 }, RULE)).toBe(false);
    expect(sameAlert(read.input!, null)).toBe(false);
  });

  it("reads thresholds in the metric's unit, as the API takes them", () => {
    expect(parseThreshold("error_rate", " 2.5 % ")).toEqual({ ok: true, value: 2.5 });
    expect(parseThreshold("cost", "$1,200")).toEqual({ ok: true, value: 1200 });
    expect(parseThreshold("p95_latency", "1500 ms")).toEqual({ ok: true, value: 1500 });
    expect(parseThreshold("calls", "1")).toEqual({ ok: true, value: 1 });
    expect(parseThreshold("calls", "1.0")).toEqual({ ok: true, value: 1 });
    expect(parseThreshold("error_rate", "2.50")).toEqual({ ok: true, value: 2.5 });
    expect(parseThreshold("error_rate", "101")).toEqual({ ok: false, error: "From 0 to 100%." });
    expect(parseThreshold("error_rate", "2.555")).toEqual({ ok: false, error: "At most two decimals." });
    expect(parseThreshold("calls", "1.5")).toEqual({ ok: false, error: "A whole number of calls." });
    expect(parseThreshold("cost", "-1").ok).toBe(false);
    expect(parseThreshold("cost", "lots").ok).toBe(false);
    expect(parseThreshold("cost", "").ok).toBe(false);
  });

  it("refuses webhook URLs the API refuses, where the browser can tell", () => {
    expect(webhookUrlProblem("https://hooks.example.com/pulse")).toBeUndefined();
    expect(webhookUrlProblem("")).toBe("A webhook URL is required.");
    expect(webhookUrlProblem("hooks.example.com")).toBe("Not a URL, such as https://hooks.example.com/pulse.");
    expect(webhookUrlProblem("http://hooks.example.com/pulse")).toBe("Webhooks are sent over https:// only.");
    expect(webhookUrlProblem("https://user:pass@hooks.example.com/")).toMatch(/^No user name or password/);
    expect(webhookUrlProblem("https://hooks.example.com/pulse#x")).toBe("No #fragment: it is never sent.");
    expect(webhookUrlProblem(`https://hooks.example.com/${"a".repeat(2048)}`)).toBe("At most 2,048 characters.");
  });

  it("names every field that needs a change", () => {
    const read = readAlertForm({ ...alertFormOf(null), name: "  ", threshold: "x", window: "0", webhookUrl: "ftp://x" });
    expect(read.input).toBeNull();
    expect(Object.keys(read.errors).sort()).toEqual(["name", "threshold", "webhookUrl", "windowMinutes"]);
    expect(readAlertForm({ ...alertFormOf(null), name: "a\u0007b", webhookUrl: "https://hooks.example.com" }).errors).toEqual({
      name: "A name of 1 to 80 characters.",
    });
  });

  it("sends a rule as it is, trimmed", () => {
    const read = readAlertForm({ ...alertFormOf(null), name: " Spend ", metric: "cost", threshold: "$9", window: "60", webhookUrl: " https://h.example.com/x " });
    expect(read.input).toEqual({
      name: "Spend",
      metric: "cost",
      comparison: "above",
      threshold: 9,
      windowMinutes: 60,
      webhookUrl: "https://h.example.com/x",
      enabled: true,
    });
  });

  it("turns a rule on and off with its settings, which members cannot", () => {
    expect(toggled(RULE, false)).toMatchObject({ name: RULE.name, threshold: 3, webhookUrl: RULE.webhookUrl, enabled: false });
    expect(toggled({ ...RULE, webhookUrl: null }, false)).toBeNull();
  });
});
