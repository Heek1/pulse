/**
 * Budget Guard's forecast as the API computes it (src/Pulse.Core/Budgets), for
 * the static demo: hourly spend in, today's and this month's spend, forecast
 * cone and state out. Periods are UTC days and months. The day expects each
 * remaining hour to cost what that hour cost on average over the last 7 days;
 * the month spreads the mean and spread of the last 14 days over the days left.
 */
import type { BudgetPeriodStatus, BudgetState, BudgetStatus, ConePoint, SpendPoint } from "../api/types";

/** The 90th percentile of the standard normal distribution. */
export const Z = 1.2815515655446004;
const DAY_HISTORY_DAYS = 7;
const MONTH_HISTORY_DAYS = 14;
const NEARING_SHARE = 0.8;
const HOUR = 3_600_000;
const DAY = 24 * HOUR;

const iso = (ms: number) => new Date(ms).toISOString();
/** Dollars to 8 decimals, like the API's numeric columns: keeps float noise out of the answers. */
const usd = (value: number) => Math.round(value * 1e8) / 1e8;
/** Rounds a forecast amount to 4 decimals, halves away from zero, like the API. */
const money = (value: number) => (Math.sign(value) * Math.round(Math.abs(value) * 1e4)) / 1e4;

export const dayStartOf = (ms: number) => Math.floor(ms / DAY) * DAY;

export function monthOf(ms: number): { start: number; end: number } {
  const date = new Date(ms);
  return {
    start: Date.UTC(date.getUTCFullYear(), date.getUTCMonth(), 1),
    end: Date.UTC(date.getUTCFullYear(), date.getUTCMonth() + 1, 1),
  };
}

/** The first hour the evaluation reads: the start of the month or 14 days before today, whichever is earlier. */
export function historyStart(now: number): number {
  return Math.min(dayStartOf(now) - MONTH_HISTORY_DAYS * DAY, monthOf(now).start);
}

/** The mean and the sample variance; no spread from fewer than two values. */
function moments(values: readonly number[]): [number, number] {
  if (values.length === 0) {
    return [0, 0];
  }

  const mean = values.reduce((sum, v) => sum + v, 0) / values.length;
  const variance = values.length < 2 ? 0 : values.reduce((sum, v) => sum + (v - mean) ** 2, 0) / (values.length - 1);
  return [mean, variance];
}

function point(at: number, spent: number, mean: number, variance: number): ConePoint {
  const band = Z * Math.sqrt(variance);
  return {
    at: iso(at),
    lowUsd: usd(Math.max(spent, spent + money(mean - band))),
    midUsd: usd(spent + money(mean)),
    highUsd: usd(spent + money(mean + band)),
  };
}

function stateOf(spent: number, expected: number, limit: number | null): BudgetState {
  if (limit === null) {
    return "ok";
  }

  if (spent >= limit) {
    return "exceeded";
  }

  return spent >= limit * NEARING_SHARE || expected > limit ? "nearing" : "ok";
}

const RANK: Readonly<Record<BudgetState, number>> = { ok: 0, nearing: 1, exceeded: 2 };

/** Spend so far from `start` at every `step` up to now, then at now. */
function actual(byHour: ReadonlyMap<number, number>, start: number, now: number, step: number): SpendPoint[] {
  const hours = [...byHour.entries()].filter(([at]) => at >= start).sort(([a], [b]) => a - b);
  const points: SpendPoint[] = [];
  let spent = 0;
  let next = 0;
  for (let at = start; at <= now; at += step) {
    while (next < hours.length && hours[next]![0] < at) {
      spent += hours[next++]![1];
    }

    points.push({ at: iso(at), spentUsd: usd(spent) });
  }

  const total = spent + hours.slice(next).reduce((sum, [, cost]) => sum + cost, 0);
  if (Date.parse(points[points.length - 1]!.at) < now) {
    points.push({ at: iso(now), spentUsd: usd(total) });
  }

  return points;
}

function period(
  start: number,
  end: number,
  spent: number,
  limit: number | null,
  cone: ConePoint[],
  points: SpendPoint[],
): BudgetPeriodStatus {
  const last = cone[cone.length - 1]!;
  return {
    start: iso(start),
    end: iso(end),
    spentUsd: usd(spent),
    limitUsd: limit,
    state: stateOf(spent, last.midUsd, limit),
    lowUsd: last.lowUsd,
    midUsd: last.midUsd,
    highUsd: last.highUsd,
    actual: points,
    cone,
  };
}

/**
 * Both periods from spend per hour (keyed by the hour's start). Days before the
 * first hour with any spend are left out of the history instead of counting as
 * free days, so a new project is not forecast as cheap.
 */
export function evaluateBudget(
  now: number,
  hours: ReadonlyMap<number, number>,
  dailyLimitUsd: number | null,
  monthlyLimitUsd: number | null,
): BudgetStatus {
  const today = dayStartOf(now);
  const month = monthOf(now);
  const from = historyStart(now);
  const byHour = new Map<number, number>();
  for (const [at, cost] of hours) {
    const hour = Math.floor(at / HOUR) * HOUR;
    if (hour >= from && hour < today + DAY) {
      byHour.set(hour, (byHour.get(hour) ?? 0) + cost);
    }
  }

  const sumFrom = (start: number) => [...byHour].reduce((sum, [at, cost]) => (at >= start ? sum + cost : sum), 0);
  const daySpent = sumFrom(today);
  const monthSpent = sumFrom(month.start);

  const days: number[][] = [];
  if (byHour.size > 0) {
    for (let day = Math.max(dayStartOf(Math.min(...byHour.keys())), from); day < today; day += DAY) {
      days.push(Array.from({ length: 24 }, (_, h) => byHour.get(day + h * HOUR) ?? 0));
    }
  }

  // Today: each hour left is expected to cost what it cost on average over the last 7 days.
  const elapsed = now - today;
  const hour = Math.floor(elapsed / HOUR);
  const leftOfHour = 1 - (elapsed - hour * HOUR) / HOUR;
  const recent = days.slice(-DAY_HISTORY_DAYS);
  const dayCone = [point(now, daySpent, 0, 0)];
  let mean = 0;
  let variance = 0;
  for (let h = hour; h < 24; h++) {
    const share = h === hour ? leftOfHour : 1;
    const [hourMean, hourVariance] = moments(recent.map((d) => d[h]!));
    mean += share * hourMean;
    variance += share * hourVariance;
    dayCone.push(point(today + (h + 1) * HOUR, daySpent, mean, variance));
  }

  // This month: the mean and spread of the last 14 days, over the days left.
  const [dailyMean, dailyVariance] = moments(days.slice(-MONTH_HISTORY_DAYS).map((d) => d.reduce((sum, c) => sum + c, 0)));
  const monthCone = [point(now, monthSpent, 0, 0)];
  for (let at = today + DAY; at <= month.end; at += DAY) {
    const left = (at - now) / DAY;
    monthCone.push(point(at, monthSpent, dailyMean * left, dailyVariance * left));
  }

  const day = period(today, today + DAY, daySpent, dailyLimitUsd, dayCone, actual(byHour, today, now, HOUR));
  const monthStatus = period(month.start, month.end, monthSpent, monthlyLimitUsd, monthCone, actual(byHour, month.start, now, DAY));
  // The worse period decides; the month wins a tie, since it lasts longer.
  const worst =
    monthStatus.state !== "ok" && RANK[monthStatus.state] >= RANK[day.state]
      ? "month"
      : day.state !== "ok"
        ? "day"
        : null;
  return {
    evaluatedAt: iso(now),
    state: worst === null ? "ok" : worst === "month" ? monthStatus.state : day.state,
    period: worst,
    day,
    month: monthStatus,
  };
}
