import { describe, expect, it } from "vitest";
import { evaluateBudget, historyStart, Z } from "./budget";

// The same cases as tests/Pulse.UnitTests/Core/BudgetEvaluationTests.cs, so the demo answers like the API.
const HOUR = 3_600_000;
const DAY = 24 * HOUR;
/** Sunday 6 December 2026, noon UTC. */
const NOON = Date.UTC(2026, 11, 6, 12);

/** A dollar in every hour of yesterday and in every hour of today before noon. */
function dollarAnHourSinceYesterday(): Map<number, number> {
  return new Map(Array.from({ length: 36 }, (_, h) => [NOON - (36 - h) * HOUR, 1]));
}

describe("the demo's budget evaluation", () => {
  it("reads history from the start of the month or 14 days ago, whichever is earlier", () => {
    expect(historyStart(NOON)).toBe(Date.UTC(2026, 10, 22));
    expect(historyStart(Date.UTC(2026, 11, 28, 9))).toBe(Date.UTC(2026, 11, 1));
  });

  it("adds up today and the month, and ignores hours outside the window", () => {
    const hours = new Map([
      [NOON - 2 * HOUR, 3],
      [NOON - 30 * 60_000, 2], // an hour need not start on the hour
      [Date.UTC(2026, 11, 2, 8), 5],
      [Date.UTC(2026, 10, 25, 9), 7], // last month: history only
      [Date.UTC(2026, 11, 7, 1), 100], // tomorrow
      [Date.UTC(2026, 10, 1), 50], // before the window
    ]);

    const status = evaluateBudget(NOON, hours, null, null);

    expect(status.day.spentUsd).toBe(5);
    expect(status.month.spentUsd).toBe(10);
    expect(status).toMatchObject({ state: "ok", period: null, evaluatedAt: "2026-12-06T12:00:00.000Z" });
    expect(status.day).toMatchObject({ start: "2026-12-06T00:00:00.000Z", end: "2026-12-07T00:00:00.000Z", limitUsd: null });
    expect(status.month).toMatchObject({ start: "2026-12-01T00:00:00.000Z", end: "2027-01-01T00:00:00.000Z" });
  });

  it("leaves out the days before the first call", () => {
    const status = evaluateBudget(NOON, dollarAnHourSinceYesterday(), null, null);

    // One day of history at $24, not fourteen days averaging under $2.
    expect(status.day.midUsd).toBe(24);
    expect(status.month.spentUsd).toBe(36);
    expect(status.month.midUsd).toBe(36 + 24 * 25.5);
    // A single day has no spread: the cone is a line.
    expect(status.month.lowUsd).toBe(status.month.midUsd);
    expect(status.month.highUsd).toBe(status.month.midUsd);
  });

  it("keeps the running total at each boundary, ending now", () => {
    const status = evaluateBudget(NOON + 30 * 60_000, dollarAnHourSinceYesterday(), null, null);

    const day = status.day.actual;
    expect(day).toHaveLength(14); // 00:00 to 12:00, then 12:30
    expect(day[0]).toEqual({ at: "2026-12-06T00:00:00.000Z", spentUsd: 0 });
    expect(day[1]!.spentUsd).toBe(1);
    expect(day[12]).toEqual({ at: "2026-12-06T12:00:00.000Z", spentUsd: 12 });
    expect(day.at(-1)).toEqual({ at: "2026-12-06T12:30:00.000Z", spentUsd: 12 });
    expect(status.month.actual.map((p) => p.spentUsd)).toEqual([0, 0, 0, 0, 0, 24, 36]);
    expect(status.month.actual[0]!.at).toBe("2026-12-01T00:00:00.000Z");
  });

  it("runs the cone from now to the end of the period, at every hour or day", () => {
    const status = evaluateBudget(NOON + 30 * 60_000, dollarAnHourSinceYesterday(), null, null);

    const day = status.day.cone;
    expect(day).toHaveLength(13); // now, then 13:00 to midnight
    expect(day[0]).toEqual({ at: "2026-12-06T12:30:00.000Z", lowUsd: 12, midUsd: 12, highUsd: 12 });
    expect(day[1]!.at).toBe("2026-12-06T13:00:00.000Z");
    expect(day.at(-1)!.at).toBe("2026-12-07T00:00:00.000Z");
    // Half of the current hour is left, then eleven whole hours at $1.
    expect(day[1]!.midUsd).toBe(12.5);
    expect(status.day.midUsd).toBe(12 + 11.5);

    const month = status.month.cone;
    expect(month.map((p) => p.at.slice(0, 10)).slice(0, 3)).toEqual(["2026-12-06", "2026-12-07", "2026-12-08"]);
    expect(month.at(-1)!.at).toBe("2027-01-01T00:00:00.000Z");
  });

  it("widens the cone with the spread of past days, never below what is spent", () => {
    // Three days of history, $20, nothing and $1: a mean of $7 and a sample variance of 127.
    const hours = new Map([
      [Date.UTC(2026, 11, 3, 10), 20],
      [Date.UTC(2026, 11, 5, 10), 1],
    ]);

    const status = evaluateBudget(NOON, hours, null, null);
    const left = (Date.UTC(2027, 0, 1) - NOON) / DAY;
    const band = Z * Math.sqrt(127 * left);

    expect(status.month.spentUsd).toBe(21);
    expect(status.month.midUsd).toBeCloseTo(21 + 7 * left, 3);
    expect(status.month.highUsd).toBeCloseTo(21 + 7 * left + band, 3);
    expect(status.month.lowUsd).toBeCloseTo(21 + 7 * left - band, 3);
    // Half a day on, the spread is wider than the mean: the low edge stops at what is spent.
    const tomorrow = status.month.cone[1]!;
    expect(tomorrow.lowUsd).toBe(21);
    expect(tomorrow.highUsd).toBeGreaterThan(tomorrow.midUsd);
  });

  it("takes the state from the worse period, the month on a tie", () => {
    const today = new Map(Array.from({ length: 12 }, (_, h) => [NOON - (12 - h) * HOUR, 1]));

    const exceeded = evaluateBudget(NOON, today, 10, 1000);
    expect(exceeded.day.state).toBe("exceeded");
    expect(exceeded.month.state).toBe("ok");
    expect(exceeded).toMatchObject({ state: "exceeded", period: "day" });

    // $12 of $14 is past 80% of both.
    expect(evaluateBudget(NOON, today, 14, 14)).toMatchObject({ state: "nearing", period: "month" });

    // $12 spent of $30 and heading for $24: fine. Of $20, it is heading over.
    const fine = evaluateBudget(NOON, dollarAnHourSinceYesterday(), 30, null);
    expect(fine.day).toMatchObject({ spentUsd: 12, midUsd: 24, state: "ok" });
    expect(fine).toMatchObject({ state: "ok", period: null });
    expect(evaluateBudget(NOON, dollarAnHourSinceYesterday(), 20, null)).toMatchObject({ state: "nearing", period: "day" });
  });
});
