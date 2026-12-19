/**
 * The demo's evaluators (docs/decisions/0044): rule evaluators on the support
 * assistant's simulated model calls, checked with the API's rules and in its
 * words, and a judge that grades a sample of the drafted answers, so a span's
 * results, an evaluator's list, the daily tallies and a judge's usage agree.
 */
import type { EvalRule, Evaluator } from "../api/types";
import { formatWhole } from "../format";
import { demoOutputText } from "./replay";
import { costUsd, hash, isBrief, stepContent, TICKETS, type TracePlan } from "./simulator";

/** A rule's empty judge settings. */
const RULE = {
  kind: "rule",
  criterion: null,
  judgeProvider: null,
  judgeModel: null,
  samplePercent: null,
  dailyLimit: null,
  lastError: null,
  lastErrorAt: null,
} as const;

/** In the order they were added, which is the order the API lists them and a span's results come in. */
export const DEMO_EVALUATORS: readonly Evaluator[] = [
  {
    id: "eval-intent-json",
    name: "Intent comes back as JSON",
    ...RULE,
    rule: "json",
    value: null,
    spanName: "classify",
    model: null,
    enabled: true,
    createdAt: "2026-10-21T14:05:00.000Z",
    updatedAt: "2026-10-21T14:05:00.000Z",
  },
  {
    id: "eval-summary-points",
    name: "Summaries list three points",
    ...RULE,
    rule: "matches",
    value: "^- .+\\n- .+\\n- .+$",
    spanName: "summarize",
    model: null,
    enabled: false,
    createdAt: "2026-10-28T11:20:00.000Z",
    updatedAt: "2026-11-24T16:02:00.000Z",
  },
  {
    id: "eval-no-refund-promises",
    name: "No refund promises",
    ...RULE,
    rule: "not_contains",
    value: "refund",
    spanName: "draft_answer",
    model: null,
    enabled: true,
    createdAt: "2026-11-03T09:40:00.000Z",
    updatedAt: "2026-11-03T09:40:00.000Z",
  },
  {
    id: "eval-short-replies",
    name: "Replies under 180 characters",
    ...RULE,
    rule: "max_length",
    value: "180",
    spanName: "draft_answer",
    model: null,
    enabled: true,
    createdAt: "2026-11-03T09:52:00.000Z",
    updatedAt: "2026-11-03T09:52:00.000Z",
  },
  {
    id: "eval-owns-the-problem",
    name: "Owns the problem",
    kind: "judge",
    rule: null,
    value: null,
    spanName: "draft_answer",
    model: null,
    enabled: true,
    createdAt: "2026-11-24T15:10:00.000Z",
    updatedAt: "2026-11-24T15:10:00.000Z",
    criterion: "Answers politely and owns the problem: it never puts the fault on the customer, their setup or their mailbox.",
    judgeProvider: "anthropic",
    judgeModel: "claude-haiku-5-5",
    samplePercent: 1,
    dailyLimit: 150,
    lastError: null,
    lastErrorAt: null,
  },
];

/**
 * What the judge answers for each ticket's drafted reply, as the model would put
 * it: the reply depends on the ticket alone, so its verdict does too.
 */
const VERDICTS: Readonly<Record<string, Outcome>> = {
  billing: { passed: true, reason: "Apologises for the double charge, says what was done and when the money arrives." },
  account: {
    passed: false,
    reason: "Says the customer's mailbox rejected the emails, which puts the fault on them, and never apologises.",
  },
  shipping: { passed: true, reason: "Polite and specific: where the parcel is and when it arrives." },
  bug: { passed: true, reason: "Thanks the customer, owns the bug and offers a way round it until the fix." },
  plan: { passed: true, reason: "Answers the question directly and politely." },
  privacy: { passed: true, reason: "Confirms the request politely and says what happens next." },
  api: { passed: true, reason: "Explains why deliveries failed and how to restore them, without blame." },
  refund: { passed: true, reason: "Apologises and resolves it with a full refund and a return label." },
};

/** Where a brief reply reads differently to the judge than the full one. */
const BRIEF_VERDICTS: Readonly<Record<string, Outcome>> = {
  billing: { passed: false, reason: "Fixes the double charge but never apologises for it, which reads as curt." },
};

const VERDICT_BY_REPLY = new Map(
  TICKETS.flatMap((ticket) => [
    [ticket.answer, VERDICTS[ticket.intent]!],
    [ticket.brief, BRIEF_VERDICTS[ticket.intent] ?? VERDICTS[ticket.intent]!],
  ]),
);

/** The judge's verdict on a reply; a reply it was not written for, such as a translation, passes. */
function judgeCheck(reply: string): Outcome {
  return VERDICT_BY_REPLY.get(reply) ?? { passed: true, reason: "Polite, and does not blame the customer." };
}

/** Whether the judge's sample takes step `index` of a trace: picked by the call, so the same calls whatever happens later. */
function sampled(evaluator: Evaluator, plan: TracePlan, index: number): boolean {
  return evaluator.kind !== "judge" || hash(plan.minute, plan.index, 700 + index) % 100 < (evaluator.samplePercent ?? 0);
}

/** The judge's own call, billed to the project's key: the call's prompt and reply in, a verdict out. */
export interface JudgeCall {
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
}

function judgeCall(evaluator: Evaluator, plan: TracePlan, index: number): JudgeCall {
  const step = plan.steps[index]!;
  const h = hash(plan.minute, plan.index, 800 + index);
  const inputTokens = 420 + (step.inputTokens ?? 0) + (step.outputTokens ?? 0);
  const outputTokens = 38 + (h % 40);
  return { inputTokens, outputTokens, costUsd: costUsd(evaluator.judgeModel ?? "", inputTokens, outputTokens) };
}

/** The calls each evaluator checked: those stored from its creation until it was turned off. */
function activeSpan(evaluator: Evaluator): { from: number; until: number | null } {
  return { from: Date.parse(evaluator.createdAt), until: evaluator.enabled ? null : Date.parse(evaluator.updatedAt) };
}

const ACTIVE = new Map(DEMO_EVALUATORS.map((evaluator) => [evaluator.id, activeSpan(evaluator)]));

export interface Outcome {
  passed: boolean;
  reason: string;
}

/** The reply without a surrounding Markdown code fence, trimmed, as the API reads it for the json rule. */
function withoutCodeFence(reply: string): string {
  let text = reply.trim();
  if (!text.startsWith("```")) {
    return text;
  }

  const firstLine = text.indexOf("\n");
  if (firstLine < 0) {
    return text;
  }

  text = text.slice(firstLine + 1).trimEnd();
  return text.endsWith("```") ? text.slice(0, -3).trim() : text;
}

/** Where JSON.parse gave up, as a line and a position on it; the start when the browser does not say. */
function jsonErrorAt(text: string, error: unknown): { line: number; position: number } {
  const offset = Number(/position (\d+)/.exec(error instanceof Error ? error.message : "")?.[1] ?? 0);
  const before = text.slice(0, offset);
  const lastBreak = before.lastIndexOf("\n");
  return { line: before.split("\n").length, position: offset - lastBreak };
}

function checkJson(reply: string): Outcome {
  const text = withoutCodeFence(reply);
  try {
    const value: unknown = JSON.parse(text);
    if (Array.isArray(value)) {
      return { passed: true, reason: "A JSON array." };
    }

    return value !== null && typeof value === "object"
      ? { passed: true, reason: "A JSON object." }
      : { passed: false, reason: "JSON, but not an object or an array." };
  } catch (error) {
    const at = jsonErrorAt(text, error);
    return { passed: false, reason: `Not valid JSON (line ${at.line}, position ${at.position}).` };
  }
}

/**
 * A rule as the API checks a reply, with its reasons. Throws a SyntaxError for
 * a pattern the browser cannot compile; the API's own patterns are .NET's.
 */
export function ruleCheck(rule: EvalRule, value: string | null): (reply: string) => Outcome {
  const text = value ?? "";
  switch (rule) {
    case "contains":
    case "not_contains": {
      const wanted = rule === "contains";
      const needle = text.toLowerCase();
      return (reply) =>
        reply.toLowerCase().includes(needle) === wanted
          ? { passed: true, reason: wanted ? `Contains "${text}".` : `Does not contain "${text}".` }
          : { passed: false, reason: wanted ? `Does not contain "${text}".` : `Contains "${text}".` };
    }
    case "matches": {
      const pattern = new RegExp(text, "i");
      return (reply) =>
        pattern.test(reply) ? { passed: true, reason: `Matches /${text}/.` } : { passed: false, reason: `No match for /${text}/.` };
    }
    case "json":
      return checkJson;
    case "max_length": {
      const limit = Number(text);
      return (reply) => ({
        passed: reply.length <= limit,
        reason: `${formatWhole(reply.length)} characters, ${reply.length <= limit ? "within" : "over"} ${formatWhole(limit)}.`,
      });
    }
  }
}

/** The reply of step `index` as the API reads it, or null when the call failed or returned no text. */
export function replyOf(plan: TracePlan, index: number): string | null {
  const step = plan.steps[index]!;
  return step.kind === "llm" && step.status === "ok" ? demoOutputText(stepContent(plan, index).output) : null;
}

const CHECKS = new Map(
  DEMO_EVALUATORS.map((evaluator) => [evaluator.id, evaluator.kind === "judge" ? judgeCheck : ruleCheck(evaluator.rule!, evaluator.value)]),
);

/**
 * Steps whose outcomes depend on nothing but the ticket, the language and the prompt's brevity, worked
 * out once per ticket, which keeps a month of tallies quick. Most replies are
 * written from the ticket alone; classify's also holds a random confidence, which
 * the JSON rule, the only one on it, does not read.
 */
const REPLY_BY_TICKET = new Set(["classify", "draft_answer", "final_answer", "reply", "summarize", "translate"]);
const outcomes = new Map<string, Outcome | null>();

function outcomeOf(evaluator: Evaluator, plan: TracePlan, index: number): Outcome | null {
  const step = plan.steps[index]!;
  const check = CHECKS.get(evaluator.id)!;
  if (!REPLY_BY_TICKET.has(step.name)) {
    const reply = replyOf(plan, index);
    return reply === null ? null : check(reply);
  }

  const key = `${evaluator.id}|${step.name}|${step.status}|${plan.ticket}|${plan.metadata.language ?? ""}|${isBrief(step.prompt)}`;
  let outcome = outcomes.get(key);
  if (outcome === undefined) {
    const reply = replyOf(plan, index);
    outcome = reply === null ? null : check(reply);
    outcomes.set(key, outcome);
  }

  return outcome;
}

export interface DemoResult {
  /** The step the result is on. */
  index: number;
  startMs: number;
  evaluator: Evaluator;
  passed: boolean;
  reason: string;
  /** When the trace was stored, as the workers check its calls as they write them; a judge's verdict comes a few seconds later. */
  evaluatedAt: number;
  /** A judge's own call; null for a rule. */
  judged: JudgeCall | null;
}

/** Whether an evaluator checks a step, by its filters only. */
export function applies(evaluator: Pick<Evaluator, "spanName" | "model">, step: TracePlan["steps"][number]): boolean {
  return (
    step.kind === "llm" &&
    (evaluator.spanName === null || evaluator.spanName === step.name) &&
    (evaluator.model === null || evaluator.model === step.model)
  );
}

/** What the demo's evaluators wrote on a trace's model calls once it was stored: by span start, then by evaluator. */
export function planResults(plan: TracePlan): DemoResult[] {
  const storedAt = plan.startMs + plan.durationMs;
  const results: DemoResult[] = [];
  for (const [index, step] of plan.steps.entries()) {
    if (step.kind !== "llm") {
      continue;
    }

    const startMs = plan.startMs + step.offsetMs;
    const endMs = startMs + step.durationMs;
    for (const evaluator of DEMO_EVALUATORS) {
      const active = ACTIVE.get(evaluator.id)!;
      if (!applies(evaluator, step) || endMs < active.from || (active.until !== null && endMs >= active.until) || !sampled(evaluator, plan, index)) {
        continue;
      }

      const outcome = outcomeOf(evaluator, plan, index);
      if (outcome === null) {
        continue;
      }

      if (evaluator.kind === "judge") {
        const judged = judgeCall(evaluator, plan, index);
        results.push({ index, startMs, evaluator, ...outcome, evaluatedAt: storedAt + 2_000 + (judged.outputTokens % 7) * 1_000, judged });
      } else {
        results.push({ index, startMs, evaluator, ...outcome, evaluatedAt: storedAt, judged: null });
      }
    }
  }

  // Stable: a span's results keep the evaluators' order.
  return results.sort((a, b) => a.startMs - b.startMs || a.index - b.index);
}
