/**
 * Evals in the dashboard (docs/decisions/0044): a rule or a judge and its scope
 * in words, the form read with the API's own checks, an evaluator's passes per
 * day and per model, what a judge spent, the line that sums up a project's
 * evaluators, and a span's results.
 */
import type { EvalKind, EvalRule, EvalTally, Evaluator, EvaluatorInput, EvaluatorsResponse, JudgeUsage, SpanEval } from "./api/types";
import { formatWhole, plural } from "./format";
import { modelProblem, providerLabel, REPLAY_PROVIDERS, startingModel } from "./replay";

export const MAX_NAME_LENGTH = 80;
export const MAX_SPAN_NAME_LENGTH = 200;
export const MAX_TEXT_LENGTH = 200;
export const MAX_PATTERN_LENGTH = 300;
export const MAX_LENGTH_LIMIT = 100_000;
export const MAX_MODEL_LENGTH = 128;
/** The most recent matching calls a preview checks. */
export const PREVIEW_CALLS = 20;
/** The most calls one recent check checks, and how far back it looks. */
export const RECENT_CALLS = 500;
export const RECENT_DAYS = 7;
/** The windows the Evals page offers; the API takes 1 to 30 days. */
export const DAY_CHOICES: readonly number[] = [7, 14, 30];
/** The reason the API gives a call it could not check. */
export const NO_REPLY = "Stored without its reply, so it is not checked.";
export const MAX_CRITERION_LENGTH = 1_000;
export const DEFAULT_SAMPLE_PERCENT = 10;
export const DEFAULT_DAILY_LIMIT = 200;
export const MAX_DAILY_LIMIT = 10_000;
/** The provider a new judge starts with. */
export const DEFAULT_JUDGE_PROVIDER = "anthropic";

const DAY_MS = 86_400_000;

interface RuleText {
  /** As a choice in the form. */
  label: string;
  /** The value field's label, or null for a rule without a value. */
  value: string | null;
  hint: string;
  placeholder: string;
}

export const RULE_TEXT: Readonly<Record<EvalRule, RuleText>> = {
  contains: {
    label: "Contains a text",
    value: "Text",
    hint: "Passes when the reply contains the text, in upper or lower case.",
    placeholder: "refund",
  },
  not_contains: {
    label: "Does not contain a text",
    value: "Text",
    hint: "Passes when the reply does not contain the text, in upper or lower case.",
    placeholder: "as an AI",
  },
  matches: {
    label: "Matches a pattern",
    value: "Pattern",
    hint: "A regular expression, in upper or lower case. Lookarounds, backreferences, atomic groups and conditionals are not supported.",
    placeholder: "ORD-\\d{5}",
  },
  json: {
    label: "Is JSON",
    value: null,
    hint: "Passes when the reply is a JSON object or array, with or without a Markdown code fence around it.",
    placeholder: "",
  },
  max_length: {
    label: "Is at most a length",
    value: "Most characters",
    hint: "Passes when the reply has at most this many characters.",
    placeholder: "600",
  },
};

/** The rule in a sentence: "Reply does not contain “refund”". */
export function ruleText(rule: EvalRule | null, value: string | null): string {
  switch (rule) {
    case "contains":
      return `Reply contains “${value ?? ""}”`;
    case "not_contains":
      return `Reply does not contain “${value ?? ""}”`;
    case "matches":
      return `Reply matches /${value ?? ""}/`;
    case "json":
      return "Reply is a JSON object or array";
    case "max_length":
      return `Reply is at most ${formatWhole(Number(value))} characters`;
    default:
      return "A rule this dashboard does not know";
  }
}

/** Which calls an evaluator checks: "draft_answer calls to gpt-5". */
export function scopeText(spanName: string | null, model: string | null): string {
  if (spanName !== null && model !== null) {
    return `${spanName} calls to ${model}`;
  }

  if (spanName !== null) {
    return `${spanName} calls`;
  }

  return model !== null ? `Calls to ${model}` : "Every model call";
}

/** Which calls a judge grades, and how many: "10% of draft_answer calls, at most 200 a day". */
export function sampleText(
  spanName: string | null,
  model: string | null,
  samplePercent: number | null,
  dailyLimit: number | null,
): string {
  const calls = spanName === null && model === null ? "model calls" : scopeText(spanName, model).replace(/^Calls/, "calls");
  const share = samplePercent === 100 ? `Every one of the ${calls}` : `${samplePercent ?? DEFAULT_SAMPLE_PERCENT}% of ${calls}`;
  return `${share}, at most ${formatWhole(dailyLimit ?? DEFAULT_DAILY_LIMIT)} a day`;
}

/** Who grades: "claude-haiku-5-5, with the project's Anthropic key". */
export function judgeText(judgeProvider: string | null, judgeModel: string | null): string {
  return `${judgeModel ?? "A model"}, with the project's ${providerLabel(judgeProvider ?? "")} key`;
}

/** What an evaluator checks in a line: a rule in words, or a judge's criterion as written. */
export function checkText(evaluator: Pick<Evaluator, "kind" | "rule" | "value" | "criterion">): string {
  return evaluator.kind === "judge" ? (evaluator.criterion ?? "") : ruleText(evaluator.rule, evaluator.value);
}

export interface LastError {
  /** What happened, in a sentence. */
  text: string;
  /** Whether the fix is the project's provider key, in its settings. */
  key: boolean;
}

/** Why a judge last left a call ungraded, from the code the workers stored. Retried failures show once every try failed. */
export function lastErrorText(code: string, judgeProvider: string | null): LastError {
  const provider = providerLabel(judgeProvider ?? "");
  switch (code) {
    case "key_missing":
      return { text: `The project has no ${provider} key.`, key: true };
    case "key_unreadable":
      return { text: `The project's ${provider} key could not be read. Save it again.`, key: true };
    case "key_rejected":
      return { text: `${provider} refused the project's key.`, key: true };
    case "refused":
      return { text: `${provider} refused the request: often a model id it does not know.`, key: false };
    case "no_verdict":
      return { text: "The model answered without a pass or a fail.", key: false };
    case "rate_limited":
      return { text: `${provider} limited the rate on every try.`, key: false };
    case "provider_error":
      return { text: `${provider} failed on every try.`, key: false };
    case "timeout":
      return { text: `${provider} did not answer in time on any try.`, key: false };
    case "network":
      return { text: `${provider} could not be reached on any try.`, key: false };
    case "unreadable":
      return { text: `${provider}'s answer could not be read on any try.`, key: false };
    default:
      return { text: `The call failed (${code}).`, key: false };
  }
}

/**
 * A pass rate that never rounds a failure away: 999 of 1,000 is 99.9%, not
 * 100%, and 1 of 1,000 is 0.1%, not 0%.
 */
export function rateText(passed: number, checked: number): string {
  if (checked === 0) {
    return "No checks";
  }

  if (passed === checked) {
    return "100%";
  }

  if (passed === 0) {
    return "0%";
  }

  const rate = Math.min(99.9, Math.max(0.1, Math.floor((passed / checked) * 1000) / 10));
  return `${rate.toFixed(1).replace(/\.0$/, "")}%`;
}

// --- Tallies ---------------------------------------------------------------------------------

export interface ModelTotals {
  model: string | null;
  passed: number;
  checked: number;
}

export interface EvalTotals {
  passed: number;
  checked: number;
  failed: number;
  /** Busiest model first. */
  models: ModelTotals[];
}

/** An evaluator's passes and checks over the window, and per model. */
export function evalTotals(tallies: readonly EvalTally[], evaluatorId: string): EvalTotals {
  const models = new Map<string | null, ModelTotals>();
  let passed = 0;
  let checked = 0;
  for (const tally of tallies) {
    if (tally.evaluatorId !== evaluatorId) {
      continue;
    }

    passed += tally.passed;
    checked += tally.checked;
    const model = models.get(tally.model) ?? { model: tally.model, passed: 0, checked: 0 };
    model.passed += tally.passed;
    model.checked += tally.checked;
    models.set(tally.model, model);
  }

  const sorted = [...models.values()].sort(
    (a, b) => b.checked - a.checked || (a.model ?? "").localeCompare(b.model ?? "", "en"),
  );
  return { passed, checked, failed: checked - passed, models: sorted };
}

/** How a day went: 0 nothing checked, 1 all passed, 2 under 5% failed, 3 under 20%, 4 more. */
export type EvalLevel = 0 | 1 | 2 | 3 | 4;

export interface EvalDay {
  /** yyyy-mm-dd, UTC. */
  day: string;
  passed: number;
  checked: number;
  level: EvalLevel;
}

export function levelOf(passed: number, checked: number): EvalLevel {
  if (checked === 0) {
    return 0;
  }

  const failed = (checked - passed) / checked;
  return failed === 0 ? 1 : failed < 0.05 ? 2 : failed < 0.2 ? 3 : 4;
}

/** The evaluator's last `days` UTC days, oldest first and today last, with days it checked nothing. */
export function evalDays(tallies: readonly EvalTally[], evaluatorId: string, days: number, now: number): EvalDay[] {
  const today = Math.floor(now / DAY_MS) * DAY_MS;
  const byDay = new Map<string, { passed: number; checked: number }>();
  for (const tally of tallies) {
    if (tally.evaluatorId === evaluatorId) {
      const day = byDay.get(tally.day) ?? { passed: 0, checked: 0 };
      day.passed += tally.passed;
      day.checked += tally.checked;
      byDay.set(tally.day, day);
    }
  }

  return Array.from({ length: days }, (_, i) => {
    const day = new Date(today - (days - 1 - i) * DAY_MS).toISOString().slice(0, 10);
    const { passed, checked } = byDay.get(day) ?? { passed: 0, checked: 0 };
    return { day, passed, checked, level: levelOf(passed, checked) };
  });
}

// --- What a judge spent -----------------------------------------------------------------------

export interface JudgeSpend {
  calls: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  unpriced: number;
  /** Calls graded today, UTC, against the daily limit. */
  today: number;
}

/** A judge's calls, tokens and cost over the window, and its calls today. */
export function judgeSpend(usage: readonly JudgeUsage[], evaluatorId: string, now: number): JudgeSpend {
  const today = new Date(Math.floor(now / DAY_MS) * DAY_MS).toISOString().slice(0, 10);
  const spend: JudgeSpend = { calls: 0, inputTokens: 0, outputTokens: 0, costUsd: 0, unpriced: 0, today: 0 };
  for (const day of usage) {
    if (day.evaluatorId !== evaluatorId) {
      continue;
    }

    spend.calls += day.calls;
    spend.inputTokens += day.inputTokens;
    spend.outputTokens += day.outputTokens;
    spend.costUsd += day.costUsd;
    spend.unpriced += day.unpriced;
    spend.today += day.day === today ? day.calls : 0;
  }

  spend.costUsd = Math.round(spend.costUsd * 1e8) / 1e8;
  return spend;
}

/** A day of the strip, for its tooltip: "12 Dec: 41 of 44 passed". */
export function dayText(day: EvalDay): string {
  const date = new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short", timeZone: "UTC" }).format(new Date(day.day));
  return day.checked === 0 ? `${date}: nothing checked` : `${date}: ${formatWhole(day.passed)} of ${formatWhole(day.checked)} passed`;
}

export interface EvalsHeadline {
  tone: "live" | "warn" | "error" | "quiet";
  title: string;
  detail: string;
}

/** The line that sums up a project's evaluators over the window. */
export function evalsHeadline(data: EvaluatorsResponse): EvalsHeadline {
  const window = `the last ${plural(data.days, "day")}`;
  if (data.evaluators.length === 0) {
    return {
      tone: "quiet",
      title: "No evaluators yet",
      detail:
        "A rule checks the reply of every model call it applies to as Pulse stores it; a judge, a model you pick, grades a sample of them. Each marks a call passed or failed.",
    };
  }

  const on = data.evaluators.filter((evaluator) => evaluator.enabled);
  const known = new Set(data.evaluators.map((evaluator) => evaluator.id));
  const tallies = data.tallies.filter((tally) => known.has(tally.evaluatorId));
  const checked = tallies.reduce((sum, tally) => sum + tally.checked, 0);
  const passed = tallies.reduce((sum, tally) => sum + tally.passed, 0);
  if (checked === 0) {
    return on.length === 0
      ? { tone: "quiet", title: "Every evaluator is off", detail: "Turn one on to check new model calls as they arrive." }
      : {
          tone: "quiet",
          title: `Nothing checked in ${window}`,
          detail: `${plural(on.length, "evaluator")} ${on.length === 1 ? "is" : "are"} on and ${on.length === 1 ? "checks" : "check"} new matching model calls as they arrive.`,
        };
  }

  const failed = checked - passed;
  if (failed === 0) {
    return {
      tone: "live",
      title: `Every check passed in ${window}`,
      detail: `${plural(checked, "check")} by ${plural(new Set(tallies.map((tally) => tally.evaluatorId)).size, "evaluator")}.`,
    };
  }

  const worst = data.evaluators
    .map((evaluator) => ({ evaluator, totals: evalTotals(tallies, evaluator.id) }))
    .filter(({ totals }) => totals.failed > 0)
    .sort((a, b) => a.totals.passed / a.totals.checked - b.totals.passed / b.totals.checked)[0]!;
  return {
    tone: failed / checked >= 0.2 ? "error" : "warn",
    title: `${plural(failed, "failed check")} in ${window}`,
    detail: `${rateText(passed, checked)} of ${plural(checked, "check")} passed. Lowest: ${worst.evaluator.name}, at ${rateText(worst.totals.passed, worst.totals.checked)}.`,
  };
}

// --- The form ---------------------------------------------------------------------------------

export interface EvalForm {
  kind: EvalKind;
  name: string;
  rule: EvalRule;
  value: string;
  spanName: string;
  model: string;
  enabled: boolean;
  criterion: string;
  judgeProvider: string;
  judgeModel: string;
  /** As typed: whole numbers once read. */
  samplePercent: string;
  dailyLimit: string;
}

export interface EvalFormErrors {
  name?: string;
  value?: string;
  spanName?: string;
  model?: string;
  criterion?: string;
  judgeProvider?: string;
  judgeModel?: string;
  samplePercent?: string;
  dailyLimit?: string;
}

/** The form for an evaluator, or for a new one; a rule's and a judge's fields both start filled, so switching keeps what was typed. */
export function evalFormOf(evaluator: Evaluator | null): EvalForm {
  const judgeProvider = evaluator?.judgeProvider ?? DEFAULT_JUDGE_PROVIDER;
  return {
    kind: evaluator?.kind ?? "rule",
    name: evaluator?.name ?? "",
    rule: evaluator?.rule ?? "contains",
    value: evaluator?.value ?? "",
    spanName: evaluator?.spanName ?? "",
    model: evaluator?.model ?? "",
    enabled: evaluator?.enabled ?? true,
    criterion: evaluator?.criterion ?? "",
    judgeProvider,
    judgeModel: evaluator?.judgeModel ?? startingModel(judgeProvider),
    samplePercent: String(evaluator?.samplePercent ?? DEFAULT_SAMPLE_PERCENT),
    dailyLimit: String(evaluator?.dailyLimit ?? DEFAULT_DAILY_LIMIT),
  };
}

/** A whole number typed into the form, within its bounds, or NaN. */
function wholeIn(text: string, max: number): number {
  const value = /^\d{1,6}$/.test(text.trim()) ? Number(text.trim()) : Number.NaN;
  return value >= 1 && value <= max ? value : Number.NaN;
}

/** What is wrong with a judge's settings, in the API's words. */
function judgeProblems(form: EvalForm): EvalFormErrors {
  const criterion = form.criterion.trim();
  return {
    criterion:
      criterion.length > 0 && criterion.length <= MAX_CRITERION_LENGTH
        ? undefined
        : `The criterion is 1 to ${formatWhole(MAX_CRITERION_LENGTH)} characters.`,
    judgeProvider: (REPLAY_PROVIDERS as readonly string[]).includes(form.judgeProvider) ? undefined : `One of ${REPLAY_PROVIDERS.join(", ")}.`,
    judgeModel: modelProblem(form.judgeModel.trim()) ?? undefined,
    samplePercent: Number.isNaN(wholeIn(form.samplePercent, 100)) ? "From 1 to 100 %." : undefined,
    dailyLimit: Number.isNaN(wholeIn(form.dailyLimit, MAX_DAILY_LIMIT)) ? `From 1 to ${formatWhole(MAX_DAILY_LIMIT)} calls a day.` : undefined,
  };
}

/** Constructs the API's non-backtracking engine refuses. */
const UNSUPPORTED_PATTERN = /\(\?<?[=!]|\(\?>|\(\?\(|\\[1-9]|\\k</;

/** What is wrong with a rule's value, in the API's words, or undefined. */
export function valueProblem(rule: EvalRule, value: string): string | undefined {
  switch (rule) {
    case "contains":
    case "not_contains":
      return value.trim().length > 0 && value.length <= MAX_TEXT_LENGTH ? undefined : `The text is 1 to ${MAX_TEXT_LENGTH} characters.`;
    case "matches":
      if (value.length === 0 || value.length > MAX_PATTERN_LENGTH) {
        return `The pattern is 1 to ${MAX_PATTERN_LENGTH} characters.`;
      }

      // Whether it compiles is the API's to say: its regular expressions are .NET's, not the browser's.
      return UNSUPPORTED_PATTERN.test(value) ? "Patterns cannot use lookarounds, backreferences, atomic groups or conditionals." : undefined;
    case "json":
      return undefined;
    case "max_length": {
      const limit = /^\d{1,6}$/.test(value) ? Number(value) : Number.NaN;
      return limit >= 1 && limit <= MAX_LENGTH_LIMIT ? undefined : `The length is a whole number from 1 to ${formatWhole(MAX_LENGTH_LIMIT)}.`;
    }
  }
}

/** A model name the API accepts: 1 to 128 visible ASCII characters. */
export function isModelName(model: string): boolean {
  return /^[\x21-\x7e]{1,128}$/.test(model);
}

/**
 * The form as the API's input, or what is wrong with it. A preview needs no
 * name, so `requireName` is false for one.
 */
export function readEvalForm(form: EvalForm, requireName = true): { input: EvaluatorInput | null; errors: EvalFormErrors } {
  let errors: EvalFormErrors = {};
  const name = form.name.trim();
  if (requireName && (name.length === 0 || name.length > MAX_NAME_LENGTH)) {
    errors.name = `The name is 1 to ${MAX_NAME_LENGTH} characters.`;
  }

  const value = form.rule === "max_length" ? form.value.trim() : form.value;
  if (form.kind === "judge") {
    errors = { ...errors, ...judgeProblems(form) };
  } else {
    errors.value = valueProblem(form.rule, value);
  }

  const spanName = form.spanName.trim();
  if (spanName.length > MAX_SPAN_NAME_LENGTH) {
    errors.spanName = `The span name is 1 to ${MAX_SPAN_NAME_LENGTH} characters.`;
  }

  const model = form.model.trim();
  if (model.length > 0 && !isModelName(model)) {
    errors.model = `The model is 1 to ${MAX_MODEL_LENGTH} visible ASCII characters.`;
  }

  const clean = Object.fromEntries(Object.entries(errors).filter(([, message]) => message !== undefined)) as EvalFormErrors;
  if (Object.keys(clean).length > 0) {
    return { input: null, errors: clean };
  }

  const scope = { name, spanName: spanName === "" ? null : spanName, model: model === "" ? null : model, enabled: form.enabled };
  if (form.kind === "judge") {
    return {
      input: {
        kind: "judge",
        ...scope,
        criterion: form.criterion.trim(),
        judgeProvider: form.judgeProvider,
        judgeModel: form.judgeModel.trim(),
        samplePercent: wholeIn(form.samplePercent, 100),
        dailyLimit: wholeIn(form.dailyLimit, MAX_DAILY_LIMIT),
      },
      errors: {},
    };
  }

  return { input: { kind: "rule", ...scope, rule: form.rule, value: form.rule === "json" ? null : value }, errors: {} };
}

/** True when saving the input would change nothing. */
export function sameEvaluator(input: EvaluatorInput, evaluator: Evaluator | null): boolean {
  if (
    evaluator === null ||
    input.kind !== evaluator.kind ||
    input.name !== evaluator.name ||
    input.spanName !== evaluator.spanName ||
    input.model !== evaluator.model ||
    input.enabled !== evaluator.enabled
  ) {
    return false;
  }

  return input.kind === "judge"
    ? input.criterion === evaluator.criterion &&
        input.judgeProvider === evaluator.judgeProvider &&
        input.judgeModel === evaluator.judgeModel &&
        input.samplePercent === evaluator.samplePercent &&
        input.dailyLimit === evaluator.dailyLimit
    : input.rule === evaluator.rule && input.value === evaluator.value;
}

/** The evaluator's settings with `enabled` set: what turning it on or off sends. */
export function toggledEvaluator(evaluator: Evaluator, enabled: boolean): EvaluatorInput {
  const scope = { name: evaluator.name, spanName: evaluator.spanName, model: evaluator.model, enabled };
  if (evaluator.kind === "judge") {
    return {
      kind: "judge",
      ...scope,
      criterion: evaluator.criterion ?? "",
      judgeProvider: evaluator.judgeProvider ?? DEFAULT_JUDGE_PROVIDER,
      judgeModel: evaluator.judgeModel ?? "",
      samplePercent: evaluator.samplePercent ?? DEFAULT_SAMPLE_PERCENT,
      dailyLimit: evaluator.dailyLimit ?? DEFAULT_DAILY_LIMIT,
    };
  }

  return { kind: "rule", ...scope, rule: evaluator.rule ?? "contains", value: evaluator.value };
}

// --- A trace's results ------------------------------------------------------------------------

/** A trace's results by span, each span's in the order the API gave them. */
export function evalsBySpan(evals: readonly SpanEval[]): ReadonlyMap<string, readonly SpanEval[]> {
  const bySpan = new Map<string, SpanEval[]>();
  for (const result of evals) {
    const list = bySpan.get(result.spanId);
    if (list === undefined) {
      bySpan.set(result.spanId, [result]);
    } else {
      list.push(result);
    }
  }

  return bySpan;
}

/** "2 of 3 checks passed", or "1 check failed" when it is the only one. */
export function checksText(results: readonly SpanEval[]): string {
  const passed = results.filter((result) => result.passed).length;
  if (results.length === 1) {
    return passed === 1 ? "1 check passed" : "1 check failed";
  }

  return `${passed} of ${results.length} checks passed`;
}
