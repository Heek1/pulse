import { describe, expect, it } from "vitest";
import type { Budget, BudgetPeriodStatus, BudgetResponse } from "./api/types";
import {
  budgetHeadline,
  coneMax,
  coneSteps,
  describeGuard,
  describeStep,
  formOf,
  GUARD_LABEL,
  parseUsd,
  periodDate,
  readBudgetForm,
  sameBudget,
  spentShare,
  usdText,
  withoutBudget,
  type BudgetForm,
} from "./budget";

const BUDGET: Budget = {
  monthlyUsd: 400,
  dailyUsd: 25,
  policy: "downgrade",
  downgrades: [{ provider: "openai", from: "gpt-4.1", to: "gpt-4.1-mini" }],
  updatedAt: "2026-12-06T09:12:44Z",
};

function period(overrides: Partial<BudgetPeriodStatus> = {}): BudgetPeriodStatus {
  return {
    start: "2026-12-06T00:00:00Z",
    end: "2026-12-07T00:00:00Z",
    spentUsd: 6,
    limitUsd: 25,
    state: "ok",
    lowUsd: 14,
    midUsd: 16,
    highUsd: 18,
    actual: [
      { at: "2026-12-06T00:00:00Z", spentUsd: 0 },
      { at: "2026-12-06T01:00:00Z", spentUsd: 2 },
      { at: "2026-12-06T01:30:00Z", spentUsd: 6 },
    ],
    cone: [
      { at: "2026-12-06T01:30:00Z", lowUsd: 6, midUsd: 6, highUsd: 6 },
      { at: "2026-12-06T02:00:00Z", lowUsd: 6.5, midUsd: 7, highUsd: 7.5 },
      { at: "2026-12-07T00:00:00Z", lowUsd: 14, midUsd: 16, highUsd: 18 },
    ],
    ...overrides,
  };
}

function response(overrides: Partial<BudgetResponse["status"]> = {}, budget: Budget | null = BUDGET): BudgetResponse {
  return {
    budget,
    status: {
      evaluatedAt: "2026-12-06T01:30:00Z",
      state: "ok",
      period: null,
      day: period(),
      month: period({ start: "2026-12-01T00:00:00Z", end: "2027-01-01T00:00:00Z", spentUsd: 118, limitUsd: 400, midUsd: 380 }),
      ...overrides,
    },
  };
}

const form = (overrides: Partial<BudgetForm> = {}): BudgetForm => ({ monthly: "400", daily: "", policy: "warn", pairs: [], ...overrides });

describe("dollar amounts", () => {
  it("reads limits the way people type them", () => {
    expect(parseUsd("")).toEqual({ ok: true, value: null });
    expect(parseUsd("  ")).toEqual({ ok: true, value: null });
    expect(parseUsd("4500")).toEqual({ ok: true, value: 4500 });
    expect(parseUsd("$4,500")).toEqual({ ok: true, value: 4500 });
    expect(parseUsd("$ 1 000.5")).toEqual({ ok: true, value: 1000.5 });
    expect(parseUsd("12.50")).toEqual({ ok: true, value: 12.5 });
    expect(parseUsd(".25")).toEqual({ ok: true, value: 0.25 });
    expect(parseUsd("1000000")).toEqual({ ok: true, value: 1_000_000 });
  });

  it("refuses what the API would refuse", () => {
    for (const text of ["12.345", "-5", "1e3", "twelve", "12.", "0x10"]) {
      expect(parseUsd(text)).toMatchObject({ ok: false, error: expect.stringMatching(/two decimals/) });
    }

    expect(parseUsd("0")).toEqual({ ok: false, error: "From $0.01 to $1,000,000." });
    expect(parseUsd("0.00")).toMatchObject({ ok: false });
    expect(parseUsd("1000000.01")).toMatchObject({ ok: false });
  });

  it("writes limits back without noise", () => {
    expect(usdText(null)).toBe("");
    expect(usdText(4500)).toBe("4500");
    expect(usdText(12.5)).toBe("12.50");
  });
});

describe("the budget form", () => {
  it("starts from the budget, or empty with the warn policy", () => {
    expect(formOf(BUDGET)).toEqual({
      monthly: "400",
      daily: "25",
      policy: "downgrade",
      pairs: [{ key: 0, provider: "openai", from: "gpt-4.1", to: "gpt-4.1-mini" }],
    });
    expect(formOf(null)).toEqual({ monthly: "", daily: "", policy: "warn", pairs: [] });
  });

  it("turns a valid form into a request, trimming pairs and ignoring empty rows", () => {
    const read = readBudgetForm(
      form({
        daily: "$25",
        policy: "downgrade",
        pairs: [
          { key: 1, provider: " OpenAI ", from: " gpt-4.1 ", to: "gpt-4.1-mini" },
          { key: 2, provider: "", from: " ", to: "" },
        ],
      }),
    );

    expect(read.errors).toEqual({});
    expect(read.input).toEqual({
      monthlyUsd: 400,
      dailyUsd: 25,
      policy: "downgrade",
      downgrades: [{ provider: "openai", from: "gpt-4.1", to: "gpt-4.1-mini" }],
    });
  });

  it("asks for at least one limit", () => {
    const read = readBudgetForm(form({ monthly: "" }));

    expect(read.input).toBeNull();
    expect(read.errors).toEqual({ monthlyUsd: "Set a monthly limit, a daily limit, or both." });
  });

  it("names the field with a bad amount", () => {
    expect(readBudgetForm(form({ daily: "abc" })).errors).toEqual({ dailyUsd: expect.stringMatching(/US dollars/) });
    expect(readBudgetForm(form({ monthly: "0" })).errors).toEqual({ monthlyUsd: "From $0.01 to $1,000,000." });
  });

  it("checks each pair as the API does", () => {
    const read = readBudgetForm(
      form({
        policy: "downgrade",
        pairs: [
          { key: 1, provider: "open ai", from: "a", to: "b" },
          { key: 2, provider: "openai", from: "gpt 4", to: "b" },
          { key: 3, provider: "openai", from: "gpt-4.1", to: "gpt-4.1" },
          { key: 4, provider: "openai", from: "gpt-4.1", to: "gpt-4.1-mini" },
          { key: 5, provider: "openai", from: "gpt-4.1", to: "gpt-5-nano" },
          { key: 6, provider: "anthropic", from: "x".repeat(129), to: "y" },
          { key: 7, provider: "google", from: "gemini-2.5-pro", to: "" },
        ],
      }),
    );

    expect(read.input).toBeNull();
    // Only the second pair from a model counts as a repeat; the first may still be fixed.
    expect(Object.keys(read.errors.pairs ?? {}).map(Number)).toEqual([1, 2, 3, 4, 5, 6, 7]);
    expect(read.errors.pairs?.[1]).toMatch(/provider/);
    expect(read.errors.pairs?.[2]).toMatch(/without spaces/);
    expect(read.errors.pairs?.[3]).toMatch(/different/);
    expect(read.errors.pairs?.[4]).toBe("openai/gpt-4.1 is already paired above.");
    expect(read.errors.pairs?.[5]).toBe("openai/gpt-4.1 is already paired above.");
  });

  it("needs a pair for the downgrade policy, and at most twenty", () => {
    expect(readBudgetForm(form({ policy: "downgrade" })).errors.downgrades).toMatch(/at least one/);
    expect(readBudgetForm(form({ policy: "block" })).errors).toEqual({});

    const many = Array.from({ length: 21 }, (_, i) => ({ key: i, provider: "openai", from: `m${i}`, to: "cheap" }));
    expect(readBudgetForm(form({ policy: "downgrade", pairs: many })).errors).toEqual({ downgrades: "At most 20 pairs." });
  });

  it("knows when saving would change nothing", () => {
    const input = readBudgetForm(formOf(BUDGET)).input!;

    expect(sameBudget(input, BUDGET)).toBe(true);
    expect(sameBudget(input, null)).toBe(false);
    expect(sameBudget({ ...input, dailyUsd: 26 }, BUDGET)).toBe(false);
    expect(sameBudget({ ...input, downgrades: [{ ...input.downgrades[0]!, to: "gpt-5-nano" }] }, BUDGET)).toBe(false);
    expect(sameBudget({ ...input, downgrades: [] }, BUDGET)).toBe(false);
  });
});

describe("the headline", () => {
  it("offers a budget when there is none, with the forecast", () => {
    const headline = budgetHeadline(response({}, null));

    expect(headline.tone).toBe("none");
    expect(headline.title).toBe("No budget yet.");
    expect(headline.detail).toMatch(/^This month is heading for \$380 and today for \$16\.00\./);
  });

  it("says spend is on track, naming each limit", () => {
    expect(budgetHeadline(response())).toEqual({
      tone: "ok",
      title: "Spend is on track.",
      detail: "This month is heading for $380 of its $400 budget; today is heading for $16.00 of its $25.00 budget.",
    });

    const dailyOnly = budgetHeadline(response({ month: period({ limitUsd: null }) }, { ...BUDGET, monthlyUsd: null }));
    expect(dailyOnly.detail).toBe("Today is heading for $16.00 of its $25.00 budget.");
  });

  it("warns when a period is heading over its limit, or past 80% of it", () => {
    const heading = budgetHeadline(
      response({ state: "nearing", period: "month", month: period({ spentUsd: 118, limitUsd: 400, midUsd: 452, state: "nearing" }) }),
    );
    expect(heading.tone).toBe("nearing");
    expect(heading.title).toBe("This month is heading over its budget.");
    expect(heading.detail).toBe(
      "Expected to end at $452 against a $400 limit, with $118 spent so far. Once spend reaches the limit, the SDK sends calls to the cheaper paired models.",
    );

    const used = budgetHeadline(
      response({ state: "nearing", period: "day", day: period({ spentUsd: 21, limitUsd: 25, midUsd: 24, state: "nearing" }) }),
    );
    expect(used.title).toBe("Today has used 84% of its budget.");
  });

  it("says what the policy does once a budget is used up", () => {
    const blocked = budgetHeadline(
      response({ state: "exceeded", period: "day", day: period({ spentUsd: 25.37, state: "exceeded" }) }, { ...BUDGET, policy: "block" }),
    );

    expect(blocked).toEqual({
      tone: "exceeded",
      title: "Today's budget is used up.",
      detail: "$25.37 spent against a $25.00 limit. Until midnight UTC the SDK stops model calls with BudgetExceeded.",
    });
  });

  it("works out the share of a limit spent", () => {
    expect(spentShare(period({ spentUsd: 21, limitUsd: 25 }))).toBe(84);
    expect(spentShare(period({ limitUsd: null }))).toBeNull();
  });
});

describe("the forecast cone", () => {
  it("lists spend so far, then the forecast, sharing now", () => {
    const steps = coneSteps(period());

    expect(steps.map((s) => new Date(s.at).toISOString().slice(11, 16))).toEqual(["00:00", "01:00", "01:30", "02:00", "00:00"]);
    expect(steps[2]).toEqual({ at: Date.parse("2026-12-06T01:30:00Z"), spent: 6, low: 6, mid: 6, high: 6, now: true });
    expect(steps[3]).toMatchObject({ spent: null, mid: 7, now: false });
    expect(steps.filter((s) => s.now)).toHaveLength(1);
  });

  it("makes room for the limit, the forecast's top and spend", () => {
    expect(coneMax(period())).toBe(25);
    expect(coneMax(period({ limitUsd: null }))).toBe(18);
    expect(coneMax(period({ limitUsd: 10, spentUsd: 30, highUsd: 12 }))).toBe(30);
  });

  it("reads each step in words, in UTC", () => {
    const [start, , now, next] = coneSteps(period());

    expect(describeStep(start!)).toBe("Dec 6, 00:00 UTC: $0 spent");
    expect(describeStep(now!)).toBe("Now, Dec 6, 01:30 UTC: $6.00 spent");
    expect(describeStep(next!)).toBe("Dec 6, 02:00 UTC: expected $7.00, likely $6.50 to $7.50");
  });
});

describe("removing a budget", () => {
  it("keeps spend and the forecast, without limits", () => {
    const before = response({ state: "exceeded", period: "day", day: period({ state: "exceeded" }) });
    const after = withoutBudget(before);

    expect(after.budget).toBeNull();
    expect(after.status).toMatchObject({ state: "ok", period: null });
    expect(after.status.day).toEqual({ ...before.status.day, limitUsd: null, state: "ok" });
    expect(after.status.month.limitUsd).toBeNull();
  });

  it("names each period on the calendar, in UTC", () => {
    const { status } = response();

    expect(periodDate("day", status.day)).toBe("Sunday, December 6");
    expect(periodDate("month", status.month)).toBe("December 2026");
  });
});

describe("what the guard did to a call", () => {
  it("says it in a sentence, with the models of a downgrade", () => {
    expect(describeGuard({ action: "downgrade", reason: "exceeded", period: "day", requestedModel: "gpt-4.1" }, "gpt-5-mini")).toBe(
      "Budget Guard sent this call to gpt-5-mini instead of gpt-4.1: the daily budget was used up.",
    );
    expect(describeGuard({ action: "downgrade", reason: "exceeded", period: "month", requestedModel: null }, "gpt-5-mini")).toBe(
      "Budget Guard sent this call to a cheaper model: the monthly budget was used up.",
    );
    expect(describeGuard({ action: "warn", reason: "exceeded", period: null, requestedModel: null }, "gpt-5-nano")).toBe(
      "This call ran as asked, with a warning from Budget Guard: the budget was used up.",
    );
    expect(describeGuard({ action: "block", reason: "unreachable", period: null, requestedModel: null }, "gpt-4.1")).toMatch(
      /^Budget Guard stopped this call .* BudgetExceeded: Pulse could not be reached/,
    );
  });

  it("marks each action with a short label", () => {
    expect([GUARD_LABEL.warn, GUARD_LABEL.downgrade, GUARD_LABEL.block]).toEqual(["Over budget", "Downgraded", "Blocked"]);
  });
});
