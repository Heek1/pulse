import { describe, expect, it } from "vitest";
import { ApiError } from "../api/client";
import type { RuleInput } from "../api/types";
import { createDemoApi, DEMO_ORGANIZATION_ID, DEMO_PROJECT_ID } from "./demoApi";
import { DEMO_EVALUATORS, planResults, replyOf, ruleCheck } from "./evals";
import { costUsd, DAY_MS, MINUTE_MS, spanIdOf, traceIdOf, tracesInMinute } from "./simulator";

/** Saturday 12 December 2026, 15:30:12 UTC. */
const NOW = Date.UTC(2026, 11, 12, 15, 30, 12);
const api = createDemoApi({ now: () => NOW });
const P = DEMO_PROJECT_ID;

const INPUT: RuleInput = { kind: "rule", name: "", rule: "contains", value: "refund", spanName: "draft_answer", model: null, enabled: true };

async function failure(promise: Promise<unknown>): Promise<ApiError> {
  const error = await promise.then(
    () => null,
    (e: unknown) => e,
  );
  expect(error).toBeInstanceOf(ApiError);
  return error as ApiError;
}

/** The plans of a few minutes an hour before NOW, which have all ended. */
function recentPlans() {
  const first = Math.floor((NOW - 60 * MINUTE_MS) / MINUTE_MS);
  return Array.from({ length: 5 }, (_, i) => tracesInMinute(first + i)).flat();
}

describe("the rules", () => {
  it("check replies with the API's reasons", () => {
    expect(ruleCheck("contains", "Refund")("We refunded it.")).toEqual({ passed: true, reason: 'Contains "Refund".' });
    expect(ruleCheck("contains", "refund")("No luck.")).toEqual({ passed: false, reason: 'Does not contain "refund".' });
    expect(ruleCheck("not_contains", "refund")("A full REFUND.")).toEqual({ passed: false, reason: 'Contains "refund".' });
    expect(ruleCheck("not_contains", "refund")("No luck.")).toEqual({ passed: true, reason: 'Does not contain "refund".' });
    expect(ruleCheck("matches", "ord-\\d{5}")("Order ORD-12345")).toEqual({ passed: true, reason: "Matches /ord-\\d{5}/." });
    expect(ruleCheck("matches", "^\\d+$")("12a")).toEqual({ passed: false, reason: "No match for /^\\d+$/." });
    expect(ruleCheck("max_length", "1000")("x".repeat(1200))).toEqual({ passed: false, reason: "1,200 characters, over 1,000." });
    expect(ruleCheck("max_length", "1000")("short")).toEqual({ passed: true, reason: "5 characters, within 1,000." });
  });

  it("read JSON with or without a code fence", () => {
    const json = ruleCheck("json", null);

    expect(json('```json\n{"intent": "billing"}\n```')).toEqual({ passed: true, reason: "A JSON object." });
    expect(json(" [1, 2] ")).toEqual({ passed: true, reason: "A JSON array." });
    expect(json('"just a string"')).toEqual({ passed: false, reason: "JSON, but not an object or an array." });
    expect(json("Sorry, I cannot.").passed).toBe(false);
    expect(json("Sorry, I cannot.").reason).toMatch(/^Not valid JSON \(line \d+, position \d+\)\.$/);
  });
});

describe("the demo evaluators", () => {
  it("check only the calls they apply to, in the order they were added", () => {
    const results = recentPlans().flatMap((plan) => planResults(plan).map((result) => ({ plan, result })));
    const names = new Set(results.map(({ plan, result }) => plan.steps[result.index]!.name));

    expect(results.length).toBeGreaterThan(20);
    expect([...names].sort()).toEqual(["classify", "draft_answer"]);
    // The summary evaluator was turned off in November and has not checked these calls.
    expect(results.some(({ result }) => result.evaluator.id === "eval-summary-points")).toBe(false);
    const draft = results.filter(({ plan, result }) => plan.steps[result.index]!.name === "draft_answer" && result.evaluator.kind === "rule");
    expect(draft.length % 2).toBe(0);
    for (let i = 0; i < draft.length; i += 2) {
      expect([draft[i]!.result.evaluator.id, draft[i + 1]!.result.evaluator.id]).toEqual(["eval-no-refund-promises", "eval-short-replies"]);
    }
  });

  it("give each call the outcome its reply has, even when worked out once per ticket", () => {
    for (const plan of recentPlans()) {
      for (const result of planResults(plan).filter((candidate) => candidate.evaluator.kind === "rule")) {
        const reply = replyOf(plan, result.index);
        expect(reply).not.toBeNull();
        expect(ruleCheck(result.evaluator.rule!, result.evaluator.value)(reply!)).toEqual({ passed: result.passed, reason: result.reason });
      }
    }
  });

  it("have a judge grade a sample of the drafted answers, a few seconds after they are stored, with its own priced call", () => {
    const plans = Array.from({ length: 180 }, (_, i) => tracesInMinute(Math.floor((NOW - 4 * 60 * MINUTE_MS) / MINUTE_MS) + i)).flat();
    const drafts = plans.flatMap((plan) => plan.steps.filter((step) => step.name === "draft_answer" && step.status === "ok"));
    const judged = plans.flatMap((plan) => planResults(plan).filter((result) => result.evaluator.kind === "judge").map((result) => ({ plan, result })));

    expect(judged.length).toBeGreaterThan(0);
    // 1% of the drafts, give or take what chance does to a few thousand calls.
    expect(judged.length / drafts.length).toBeGreaterThan(0.004);
    expect(judged.length / drafts.length).toBeLessThan(0.02);
    for (const { plan, result } of judged) {
      expect(plan.steps[result.index]!.name).toBe("draft_answer");
      expect(result.evaluatedAt).toBeGreaterThan(plan.startMs + plan.durationMs);
      const call = result.judged!;
      expect(call.costUsd).toBe(costUsd("claude-haiku-5-5", call.inputTokens, call.outputTokens));
      expect(call.costUsd).toBeGreaterThan(0);
    }

    expect(planResults(judged[0]!.plan)).toEqual(planResults(judged[0]!.plan));
  });

  it("both pass and fail calls, so the page has something to show", () => {
    const outcomes = recentPlans().flatMap(planResults);

    expect(outcomes.some((result) => result.passed)).toBe(true);
    expect(outcomes.some((result) => !result.passed)).toBe(true);
    expect(outcomes.filter((result) => result.evaluator.id === "eval-intent-json").every((result) => result.passed)).toBe(true);
  });
});

describe("the demo API", () => {
  it("lists the evaluators with a week of tallies that agree with the results", async () => {
    const list = await api.evaluators(P, 1);

    expect(list.evaluators.map((evaluator) => evaluator.id)).toEqual(DEMO_EVALUATORS.map((evaluator) => evaluator.id));
    expect(list).toMatchObject({ days: 1, maxEvaluators: 20 });
    expect(new Set(list.tallies.map((tally) => tally.day))).toEqual(new Set(["2026-12-12"]));
    const refunds = list.tallies.filter((tally) => tally.evaluatorId === "eval-no-refund-promises");
    const failed = refunds.reduce((sum, tally) => sum + tally.checked - tally.passed, 0);
    expect(failed).toBeGreaterThan(0);

    // The judge's usage is what it spent grading the calls it has results on, and stays within its daily limit.
    const judge = DEMO_EVALUATORS.find((evaluator) => evaluator.kind === "judge")!;
    const graded = list.tallies.filter((tally) => tally.evaluatorId === judge.id).reduce((sum, tally) => sum + tally.checked, 0);
    expect(list.usage).toEqual([expect.objectContaining({ evaluatorId: judge.id, day: "2026-12-12", calls: graded, unpriced: 0 })]);
    expect(graded).toBeGreaterThan(0);
    expect(graded).toBeLessThan(judge.dailyLimit!);
    expect(list.usage[0]!.costUsd).toBeGreaterThan(0);

    const failures = await api.evalResults(P, "eval-no-refund-promises", true, 1);
    expect(failures.results.length).toBe(Math.min(100, failed));
    expect(failures.results.every((result) => !result.passed && result.reason === 'Contains "refund".')).toBe(true);
    const starts = failures.results.map((result) => Date.parse(result.startedAt));
    expect(starts).toEqual([...starts].sort((a, b) => b - a));
    expect(starts.every((start) => start >= NOW - (NOW % DAY_MS) && start < NOW)).toBe(true);
  });

  it("finds no failures without scanning when the tallies have none", async () => {
    expect((await api.evalResults(P, "eval-intent-json", true, 1)).results).toEqual([]);
    expect((await api.evalResults(P, "eval-summary-points", false, 7)).results).toEqual([]);
  });

  it("shows a trace's results on its spans", async () => {
    const plan = recentPlans().find((candidate) => planResults(candidate).some((result) => !result.passed))!;
    const detail = await api.trace(P, traceIdOf(plan));
    const expected = planResults(plan).map((result) => ({
      spanId: spanIdOf(plan, result.index),
      evaluatorId: result.evaluator.id,
      name: result.evaluator.name,
      passed: result.passed,
      reason: result.reason,
    }));

    const shown = detail.evals.map(({ spanId, evaluatorId, name, passed, reason }) => ({ spanId, evaluatorId, name, passed, reason }));
    expect(shown).toEqual(expected);
    expect(detail.evals.filter((result) => result.evaluatorId !== "eval-owns-the-problem").every((result) => result.evaluatedAt === detail.trace.endedAt)).toBe(true);
  });

  it("previews a rule on the 20 most recent matching calls", async () => {
    const preview = await api.previewEvaluator(P, INPUT);

    expect(preview.calls).toHaveLength(20);
    expect(preview.calls.every((call) => call.name === "draft_answer")).toBe(true);
    const starts = preview.calls.map((call) => Date.parse(call.startedAt));
    expect(starts).toEqual([...starts].sort((a, b) => b - a));
    expect(starts.every((start) => start < NOW && start > NOW - 30 * MINUTE_MS)).toBe(true);
    expect(preview.calls.some((call) => call.passed === true)).toBe(true);
  });

  it("previews calls without a reply as not checked", async () => {
    const preview = await api.previewEvaluator(P, { ...INPUT, spanName: "plan", rule: "json", value: null });

    expect(preview.calls.length).toBeGreaterThan(0);
    expect(preview.calls.every((call) => call.passed === null && call.reason === "Stored without its reply, so it is not checked.")).toBe(true);
  });

  it("refuses a rule the API refuses", async () => {
    expect((await failure(api.previewEvaluator(P, { ...INPUT, value: "" }))).field("value")).toBe("The text is 1 to 200 characters.");
    expect((await failure(api.previewEvaluator(P, { ...INPUT, rule: "json", value: "x" }))).field("value")).toBe("The json rule takes no value.");
    expect((await failure(api.previewEvaluator(P, { ...INPUT, rule: "matches", value: "(" }))).field("value")).toMatch(/^The pattern does not compile: /);
    expect((await failure(api.previewEvaluator(P, { ...INPUT, model: "gpt 5" }))).field("model")).toBe("The model is 1 to 128 visible ASCII characters.");
    expect((await failure(api.evaluators(P, 31))).field("days")).toBe("From 1 to 30.");
    expect((await failure(api.evalResults(P, "nope", false))).status).toBe(404);
  });

  it("added each evaluator in the audit log, as it was then", async () => {
    const log = (await api.audit(DEMO_ORGANIZATION_ID, { limit: 100 })).items;

    for (const evaluator of DEMO_EVALUATORS) {
      const added = log.find((entry) => entry.action === "evaluator.created" && entry.subject === evaluator.id);
      expect(added?.at).toBe(evaluator.createdAt);
      expect(added?.details).toMatchObject({ name: evaluator.name, kind: evaluator.kind, spanName: evaluator.spanName! });
      expect(added?.details?.rule).toBe(evaluator.rule ?? undefined);
      expect(added?.details?.value).toBe(evaluator.value ?? undefined);
      expect(added?.details?.criterion).toBe(evaluator.criterion ?? undefined);
      expect(added?.details?.judgeModel).toBe(evaluator.judgeModel ?? undefined);
      expect(added?.details?.samplePercent).toBe(evaluator.samplePercent?.toString());
      expect(added?.details?.dailyLimit).toBe(evaluator.dailyLimit?.toString());
    }
  });

  it("is read-only", async () => {
    for (const change of [
      api.createEvaluator(P, { ...INPUT, name: "x" }),
      api.updateEvaluator(P, "eval-intent-json", { ...INPUT, name: "x" }),
      api.removeEvaluator(P, "eval-intent-json"),
      api.checkRecentEvaluator(P, "eval-intent-json"),
    ]) {
      expect((await failure(change)).code).toBe("demo_read_only");
    }
  });
});
