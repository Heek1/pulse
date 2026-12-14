import { describe, expect, it } from "vitest";
import type { EvalTally, Evaluator, EvaluatorsResponse, JudgeUsage, SpanEval } from "./api/types";
import {
  checksText,
  checkText,
  dayText,
  evalDays,
  evalFormOf,
  evalsBySpan,
  evalsHeadline,
  evalTotals,
  judgeSpend,
  judgeText,
  lastErrorText,
  levelOf,
  rateText,
  readEvalForm,
  ruleText,
  sameEvaluator,
  sampleText,
  scopeText,
  toggledEvaluator,
  valueProblem,
} from "./evals";

/** Saturday 12 December 2026, 15:30 UTC. */
const NOW = Date.UTC(2026, 11, 12, 15, 30);

const EVALUATOR: Evaluator = {
  id: "e1",
  name: "No refund promises",
  kind: "rule",
  rule: "not_contains",
  value: "refund",
  spanName: "draft_answer",
  model: null,
  enabled: true,
  createdAt: "2026-11-03T09:40:00.000Z",
  updatedAt: "2026-11-03T09:40:00.000Z",
  criterion: null,
  judgeProvider: null,
  judgeModel: null,
  samplePercent: null,
  dailyLimit: null,
  lastError: null,
  lastErrorAt: null,
};

const JUDGE: Evaluator = {
  ...EVALUATOR,
  id: "j1",
  name: "Polite",
  kind: "judge",
  rule: null,
  value: null,
  criterion: "Answers politely, without blaming the customer.",
  judgeProvider: "anthropic",
  judgeModel: "claude-haiku-5-5",
  samplePercent: 20,
  dailyLimit: 150,
};

const tally = (day: string, passed: number, checked: number, model: string | null = "gpt-5", evaluatorId = "e1"): EvalTally => ({
  evaluatorId,
  day,
  model,
  passed,
  checked,
});

const response = (evaluators: Evaluator[], tallies: EvalTally[]): EvaluatorsResponse => ({ evaluators, tallies, usage: [], days: 7, maxEvaluators: 20 });

describe("rules in words", () => {
  it("says what each rule checks", () => {
    expect(ruleText("contains", "refund")).toBe("Reply contains “refund”");
    expect(ruleText("not_contains", "as an AI")).toBe("Reply does not contain “as an AI”");
    expect(ruleText("matches", "ORD-\\d+")).toBe("Reply matches /ORD-\\d+/");
    expect(ruleText("json", null)).toBe("Reply is a JSON object or array");
    expect(ruleText("max_length", "1200")).toBe("Reply is at most 1,200 characters");
    expect(ruleText(null, null)).toBe("A rule this dashboard does not know");
  });

  it("says which calls an evaluator checks", () => {
    expect(scopeText(null, null)).toBe("Every model call");
    expect(scopeText("draft_answer", null)).toBe("draft_answer calls");
    expect(scopeText(null, "gpt-5")).toBe("Calls to gpt-5");
    expect(scopeText("draft_answer", "gpt-5")).toBe("draft_answer calls to gpt-5");
  });

  it("says what a judge grades, how much of it and with what", () => {
    expect(checkText(JUDGE)).toBe("Answers politely, without blaming the customer.");
    expect(checkText(EVALUATOR)).toBe("Reply does not contain “refund”");
    expect(sampleText("draft_answer", null, 20, 150)).toBe("20% of draft_answer calls, at most 150 a day");
    expect(sampleText(null, "gpt-5", 100, 10_000)).toBe("Every one of the calls to gpt-5, at most 10,000 a day");
    expect(sampleText(null, null, 5, 200)).toBe("5% of model calls, at most 200 a day");
    expect(judgeText("anthropic", "claude-haiku-5-5")).toBe("claude-haiku-5-5, with the project's Anthropic key");
  });

  it("says why a judge left a call ungraded, and when the key is the fix", () => {
    expect(lastErrorText("key_rejected", "openai")).toEqual({ text: "OpenAI refused the project's key.", key: true });
    expect(lastErrorText("key_missing", "anthropic")).toEqual({ text: "The project has no Anthropic key.", key: true });
    expect(lastErrorText("rate_limited", "anthropic")).toEqual({ text: "Anthropic limited the rate on every try.", key: false });
    expect(lastErrorText("no_verdict", "anthropic").text).toBe("The model answered without a pass or a fail.");
    expect(lastErrorText("brand_new", "anthropic").text).toBe("The call failed (brand_new).");
  });

  it("never rounds a failure away from a pass rate", () => {
    expect(rateText(0, 0)).toBe("No checks");
    expect(rateText(10, 10)).toBe("100%");
    expect(rateText(0, 10)).toBe("0%");
    expect(rateText(9_999, 10_000)).toBe("99.9%");
    expect(rateText(1, 10_000)).toBe("0.1%");
    expect(rateText(3, 4)).toBe("75%");
    expect(rateText(2, 3)).toBe("66.6%");
  });
});

describe("tallies", () => {
  it("adds up an evaluator's checks, busiest model first", () => {
    const totals = evalTotals(
      [tally("2026-12-11", 40, 44), tally("2026-12-12", 9, 10, "gpt-5-mini"), tally("2026-12-12", 20, 20), tally("2026-12-12", 1, 1, null, "e2")],
      "e1",
    );

    expect(totals).toEqual({
      passed: 69,
      checked: 74,
      failed: 5,
      models: [
        { model: "gpt-5", passed: 60, checked: 64 },
        { model: "gpt-5-mini", passed: 9, checked: 10 },
      ],
    });
  });

  it("grades a day by the share that failed", () => {
    expect([levelOf(0, 0), levelOf(10, 10), levelOf(97, 100), levelOf(90, 100), levelOf(70, 100)]).toEqual([0, 1, 2, 3, 4]);
  });

  it("lays out the last days oldest first, today last, with the days nothing was checked", () => {
    const days = evalDays([tally("2026-12-12", 9, 10), tally("2026-12-12", 5, 5, "gpt-5-mini"), tally("2026-12-10", 4, 4)], "e1", 3, NOW);

    expect(days).toEqual([
      { day: "2026-12-10", passed: 4, checked: 4, level: 1 },
      { day: "2026-12-11", passed: 0, checked: 0, level: 0 },
      { day: "2026-12-12", passed: 14, checked: 15, level: 3 },
    ]);
    expect(dayText(days[2]!)).toBe("12 Dec: 14 of 15 passed");
    expect(dayText(days[1]!)).toBe("11 Dec: nothing checked");
  });
});

describe("what a judge spent", () => {
  const usage = (evaluatorId: string, day: string, calls: number, costUsd: number, unpriced = 0): JudgeUsage => ({
    evaluatorId,
    day,
    calls,
    inputTokens: calls * 900,
    outputTokens: calls * 60,
    costUsd,
    unpriced,
  });

  it("adds up the window, and counts today's calls against the daily limit", () => {
    const spend = judgeSpend([usage("j1", "2026-12-11", 140, 0.0168), usage("j1", "2026-12-12", 61, 0.00732, 2), usage("j2", "2026-12-12", 9, 0.001)], "j1", NOW);

    expect(spend).toEqual({ calls: 201, inputTokens: 180_900, outputTokens: 12_060, costUsd: 0.02412, unpriced: 2, today: 61 });
    expect(judgeSpend([], "j1", NOW)).toEqual({ calls: 0, inputTokens: 0, outputTokens: 0, costUsd: 0, unpriced: 0, today: 0 });
  });
});

describe("the headline", () => {
  it("invites the first evaluator", () => {
    expect(evalsHeadline(response([], [])).title).toBe("No evaluators yet");
  });

  it("tells evaluators that are off from evaluators with nothing to check", () => {
    expect(evalsHeadline(response([{ ...EVALUATOR, enabled: false }], [])).title).toBe("Every evaluator is off");
    expect(evalsHeadline(response([EVALUATOR], []))).toEqual({
      tone: "quiet",
      title: "Nothing checked in the last 7 days",
      detail: "1 evaluator is on and checks new matching model calls as they arrive.",
    });
  });

  it("names the evaluator with the lowest pass rate", () => {
    const short: Evaluator = { ...EVALUATOR, id: "e2", name: "Short replies" };
    const headline = evalsHeadline(response([EVALUATOR, short], [tally("2026-12-12", 95, 100), tally("2026-12-12", 50, 100, "gpt-5", "e2")]));

    expect(headline).toEqual({
      tone: "error",
      title: "55 failed checks in the last 7 days",
      detail: "72.5% of 200 checks passed. Lowest: Short replies, at 50%.",
    });
  });

  it("is calm when every check passed, and ignores results of removed evaluators", () => {
    const headline = evalsHeadline(response([EVALUATOR], [tally("2026-12-12", 10, 10), tally("2026-12-12", 0, 5, null, "gone")]));

    expect(headline).toEqual({ tone: "live", title: "Every check passed in the last 7 days", detail: "10 checks by 1 evaluator." });
  });
});

describe("the form", () => {
  it("reads an evaluator into the form and back without a change", () => {
    const read = readEvalForm(evalFormOf(EVALUATOR));

    expect(read.errors).toEqual({});
    expect(sameEvaluator(read.input!, EVALUATOR)).toBe(true);
    expect(sameEvaluator(read.input!, null)).toBe(false);
  });

  it("trims names and filters, and sends empty filters as none", () => {
    const read = readEvalForm({ ...evalFormOf(null), name: "  Short  ", rule: "max_length", value: " 600 ", spanName: "  ", model: " gpt-5 " });

    expect(read.input).toEqual({ kind: "rule", name: "Short", rule: "max_length", value: "600", spanName: null, model: "gpt-5", enabled: true });
  });

  it("sends no value for the json rule", () => {
    expect(readEvalForm({ ...evalFormOf(null), name: "JSON", rule: "json", value: "left over" }).input).toMatchObject({ kind: "rule", value: null });
  });

  it("refuses what the API refuses, in its words", () => {
    const read = readEvalForm({ ...evalFormOf(null), name: " ", rule: "contains", value: "  ", spanName: "x".repeat(201), model: "gpt 5" });

    expect(read.input).toBeNull();
    expect(read.errors).toEqual({
      name: "The name is 1 to 80 characters.",
      value: "The text is 1 to 200 characters.",
      spanName: "The span name is 1 to 200 characters.",
      model: "The model is 1 to 128 visible ASCII characters.",
    });
  });

  it("needs no name for a preview", () => {
    expect(readEvalForm({ ...evalFormOf(null), value: "refund" }, false).errors).toEqual({});
  });

  it("checks each rule's value", () => {
    expect(valueProblem("matches", "")).toBe("The pattern is 1 to 300 characters.");
    expect(valueProblem("matches", "(?<=order )\\d+")).toBe("Patterns cannot use lookarounds, backreferences, atomic groups or conditionals.");
    expect(valueProblem("matches", "(a)\\1")).toBe("Patterns cannot use lookarounds, backreferences, atomic groups or conditionals.");
    expect(valueProblem("matches", "ORD-\\d{5}")).toBeUndefined();
    expect(valueProblem("max_length", "0")).toBe("The length is a whole number from 1 to 100,000.");
    expect(valueProblem("max_length", "100001")).toBe("The length is a whole number from 1 to 100,000.");
    expect(valueProblem("max_length", "1.5")).toBe("The length is a whole number from 1 to 100,000.");
    expect(valueProblem("max_length", "100000")).toBeUndefined();
    expect(valueProblem("json", "")).toBeUndefined();
  });

  it("turns an evaluator on or off with its other settings as they are", () => {
    expect(toggledEvaluator(EVALUATOR, false)).toEqual({
      kind: "rule",
      name: "No refund promises",
      rule: "not_contains",
      value: "refund",
      spanName: "draft_answer",
      model: null,
      enabled: false,
    });
  });
});

describe("the judge form", () => {
  it("starts a new judge on a small model with the defaults, and reads one back without a change", () => {
    const form = evalFormOf(null);
    expect([form.kind, form.judgeProvider, form.judgeModel, form.samplePercent, form.dailyLimit]).toEqual(["rule", "anthropic", "claude-haiku-5-5", "10", "200"]);

    const read = readEvalForm(evalFormOf(JUDGE));
    expect(read.errors).toEqual({});
    expect(read.input).toEqual({
      kind: "judge",
      name: "Polite",
      spanName: "draft_answer",
      model: null,
      enabled: true,
      criterion: "Answers politely, without blaming the customer.",
      judgeProvider: "anthropic",
      judgeModel: "claude-haiku-5-5",
      samplePercent: 20,
      dailyLimit: 150,
    });
    expect(sameEvaluator(read.input!, JUDGE)).toBe(true);
    expect(sameEvaluator({ ...(read.input as Extract<typeof read.input, { kind: "judge" }>), dailyLimit: 151 }, JUDGE)).toBe(false);
    expect(sameEvaluator(readEvalForm(evalFormOf(EVALUATOR)).input!, JUDGE)).toBe(false);
  });

  it("refuses a judge's settings the API refuses, in its words, and ignores the rule's", () => {
    const read = readEvalForm({
      ...evalFormOf(null),
      kind: "judge",
      name: "Polite",
      value: "",
      criterion: "   ",
      judgeProvider: "google",
      judgeModel: "",
      samplePercent: "0",
      dailyLimit: "10001",
    });

    expect(read.input).toBeNull();
    expect(read.errors).toEqual({
      criterion: "The criterion is 1 to 1,000 characters.",
      judgeProvider: "One of openai, anthropic.",
      judgeModel: "A model id of 1 to 128 visible ASCII characters, such as gpt-4.1-mini.",
      samplePercent: "From 1 to 100 %.",
      dailyLimit: "From 1 to 10,000 calls a day.",
    });
    expect(readEvalForm({ ...evalFormOf(JUDGE), samplePercent: "12.5" }).errors).toEqual({ samplePercent: "From 1 to 100 %." });
  });

  it("turns a judge on or off with its settings as they are", () => {
    expect(toggledEvaluator(JUDGE, false)).toEqual({
      kind: "judge",
      name: "Polite",
      spanName: "draft_answer",
      model: null,
      enabled: false,
      criterion: "Answers politely, without blaming the customer.",
      judgeProvider: "anthropic",
      judgeModel: "claude-haiku-5-5",
      samplePercent: 20,
      dailyLimit: 150,
    });
  });
});

describe("a trace's results", () => {
  const result = (spanId: string, evaluatorId: string, passed: boolean): SpanEval => ({
    spanId,
    evaluatorId,
    name: evaluatorId,
    passed,
    reason: passed ? "Fine." : "Not fine.",
    evaluatedAt: "2026-12-12T15:00:00.000Z",
  });

  it("groups results by span, in the order they came", () => {
    const bySpan = evalsBySpan([result("s1", "a", true), result("s2", "a", false), result("s1", "b", false)]);

    expect([...bySpan.keys()]).toEqual(["s1", "s2"]);
    expect(bySpan.get("s1")!.map((r) => r.evaluatorId)).toEqual(["a", "b"]);
  });

  it("sums up a span's checks", () => {
    expect(checksText([result("s1", "a", true)])).toBe("1 check passed");
    expect(checksText([result("s1", "a", false)])).toBe("1 check failed");
    expect(checksText([result("s1", "a", true), result("s1", "b", false)])).toBe("1 of 2 checks passed");
  });
});
