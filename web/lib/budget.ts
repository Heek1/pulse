/**
 * Budget Guard in the dashboard (docs/decisions/0026): reading the budget form
 * with the API's own rules, the sentence that sums up where spend stands, and
 * the steps of a period's forecast cone that the chart and its table read.
 */
import type {
  Budget,
  BudgetInput,
  BudgetPeriod,
  BudgetPeriodStatus,
  BudgetPolicy,
  BudgetResponse,
  BudgetState,
  GuardAction,
  ModelDowngrade,
  SpanGuard,
} from "./api/types";
import { formatCost } from "./format";

export const MIN_USD = 0.01;
export const MAX_USD = 1_000_000;
export const MAX_DOWNGRADES = 20;
const MAX_MODEL_LENGTH = 128;
const PROVIDER = /^[a-z0-9][a-z0-9._-]{0,63}$/;
/** Visible ASCII, as the API checks model ids: no spaces, nothing that could pass for another id. */
const MODEL = /^[\x21-\x7e]+$/;

export const POLICY_TEXT: Readonly<Record<BudgetPolicy, { label: string; summary: string }>> = {
  warn: {
    label: "Warn",
    summary: "Calls run as asked. The SDK logs a warning and marks each call's span.",
  },
  downgrade: {
    label: "Downgrade",
    summary: "Calls to a paired model go to its cheaper pair instead. Calls to other models run as asked, with a warning.",
  },
  block: {
    label: "Block",
    summary: "The SDK raises BudgetExceeded instead of calling the model, so your app can fall back or tell the user.",
  },
};

export const STATE_LABEL: Readonly<Record<BudgetState, string>> = {
  ok: "On track",
  nearing: "Nearing the limit",
  exceeded: "Limit reached",
};

/** What the policy does from now on, finishing "Until midnight UTC the SDK …". */
const POLICY_EFFECT: Readonly<Record<BudgetPolicy, string>> = {
  warn: "warns about each model call",
  downgrade: "sends calls to the cheaper paired models",
  block: "stops model calls with BudgetExceeded",
};

// --- The form ------------------------------------------------------------------------------

export interface PairDraft {
  /** Keeps a row's identity while rows are added and removed. */
  key: number;
  provider: string;
  from: string;
  to: string;
}

export interface BudgetForm {
  monthly: string;
  daily: string;
  policy: BudgetPolicy;
  pairs: PairDraft[];
}

export interface FormErrors {
  monthlyUsd?: string;
  dailyUsd?: string;
  downgrades?: string;
  /** What is wrong with a pair, by its key. */
  pairs?: Record<number, string>;
}

/** A limit as the form shows it: "4500", "12.50", or empty for none. */
export function usdText(value: number | null): string {
  if (value === null) {
    return "";
  }

  return Number.isInteger(value) ? String(value) : value.toFixed(2);
}

/** The form for a budget, or an empty one. */
export function formOf(budget: Budget | null): BudgetForm {
  return {
    monthly: usdText(budget?.monthlyUsd ?? null),
    daily: usdText(budget?.dailyUsd ?? null),
    policy: budget?.policy ?? "warn",
    pairs: (budget?.downgrades ?? []).map((pair, key) => ({ key, ...pair })),
  };
}

export type ParsedUsd = { ok: true; value: number | null } | { ok: false; error: string };

/**
 * A limit typed in US dollars: "4500", "$4,500", "12.5". Empty means no limit.
 * Whole cents only, from $0.01 to $1,000,000, as the API accepts.
 */
export function parseUsd(text: string): ParsedUsd {
  const plain = text.trim().replace(/^\$\s*/, "").replace(/[,\s_]/g, "");
  if (plain === "") {
    return { ok: true, value: null };
  }

  if (!/^\d+(\.\d{1,2})?$/.test(plain) && !/^\.\d{1,2}$/.test(plain)) {
    return { ok: false, error: "Use an amount in US dollars with at most two decimals, such as 250 or 12.50." };
  }

  const value = Math.round(Number(plain) * 100) / 100;
  if (value < MIN_USD || value > MAX_USD) {
    return { ok: false, error: "From $0.01 to $1,000,000." };
  }

  return { ok: true, value };
}

/** A pair as the API takes it: trimmed, the provider in lowercase. */
function cleanPair(pair: PairDraft): ModelDowngrade {
  return { provider: pair.provider.trim().toLowerCase(), from: pair.from.trim(), to: pair.to.trim() };
}

function pairProblem(pair: ModelDowngrade): string | undefined {
  if (!PROVIDER.test(pair.provider)) {
    return "Name the provider as the SDK reports it, such as openai or anthropic.";
  }

  for (const model of [pair.from, pair.to]) {
    if (model === "" || model.length > MAX_MODEL_LENGTH || !MODEL.test(model)) {
      return `Name both models: 1 to ${MAX_MODEL_LENGTH} characters, without spaces.`;
    }
  }

  return pair.from === pair.to ? "Pair the model with a different, cheaper one." : undefined;
}

/**
 * Checks the form with the API's rules (src/Pulse.Core/Budgets/BudgetRules.cs)
 * and turns it into a request. Rows left wholly empty are ignored.
 */
export function readBudgetForm(form: BudgetForm): { input: BudgetInput | null; errors: FormErrors } {
  const errors: FormErrors = {};
  const monthly = parseUsd(form.monthly);
  const daily = parseUsd(form.daily);
  if (!monthly.ok) {
    errors.monthlyUsd = monthly.error;
  }

  if (!daily.ok) {
    errors.dailyUsd = daily.error;
  }

  if (monthly.ok && daily.ok && monthly.value === null && daily.value === null) {
    errors.monthlyUsd = "Set a monthly limit, a daily limit, or both.";
  }

  const rows = form.pairs.filter((pair) => `${pair.provider}${pair.from}${pair.to}`.trim() !== "");
  const pairs: ModelDowngrade[] = [];
  const seen = new Set<string>();
  const pairErrors: Record<number, string> = {};
  for (const row of rows) {
    const pair = cleanPair(row);
    const id = `${pair.provider}\u0000${pair.from}`;
    const problem = pairProblem(pair) ?? (seen.has(id) ? `${pair.provider}/${pair.from} is already paired above.` : undefined);
    if (problem !== undefined) {
      pairErrors[row.key] = problem;
    }

    seen.add(id);
    pairs.push(pair);
  }

  if (Object.keys(pairErrors).length > 0) {
    errors.pairs = pairErrors;
  }

  if (pairs.length > MAX_DOWNGRADES) {
    errors.downgrades = `At most ${MAX_DOWNGRADES} pairs.`;
  } else if (form.policy === "downgrade" && pairs.length === 0) {
    errors.downgrades = "Pair at least one model with a cheaper one, or choose another policy.";
  }

  const valid = Object.keys(errors).length === 0 && monthly.ok && daily.ok;
  return {
    input: valid ? { monthlyUsd: monthly.value, dailyUsd: daily.value, policy: form.policy, downgrades: pairs } : null,
    errors,
  };
}

/** True when saving the input would change nothing. */
export function sameBudget(input: BudgetInput, budget: Budget | null): boolean {
  return (
    budget !== null &&
    input.monthlyUsd === budget.monthlyUsd &&
    input.dailyUsd === budget.dailyUsd &&
    input.policy === budget.policy &&
    input.downgrades.length === budget.downgrades.length &&
    input.downgrades.every((pair, i) => {
      const other = budget.downgrades[i]!;
      return pair.provider === other.provider && pair.from === other.from && pair.to === other.to;
    })
  );
}

// --- Where spend stands --------------------------------------------------------------------

const NAME: Readonly<Record<BudgetPeriod, { title: string; lower: string; possessive: string; until: string }>> = {
  day: { title: "Today", lower: "today", possessive: "Today's", until: "midnight UTC" },
  month: { title: "This month", lower: "this month", possessive: "This month's", until: "the end of the month (UTC)" },
};

export function periodTitle(period: BudgetPeriod): string {
  return NAME[period].title;
}

/** The share of the limit spent, as a whole percentage; null without a limit. */
export function spentShare(period: BudgetPeriodStatus): number | null {
  return period.limitUsd === null || period.limitUsd <= 0 ? null : Math.floor((period.spentUsd / period.limitUsd) * 100);
}

export interface Headline {
  /** "none" without a budget. */
  tone: BudgetState | "none";
  title: string;
  detail: string;
}

function heading(period: BudgetPeriodStatus, name: string): string {
  return period.limitUsd === null
    ? `${name} is heading for ${formatCost(period.midUsd)}`
    : `${name} is heading for ${formatCost(period.midUsd)} of its ${formatCost(period.limitUsd)} budget`;
}

/** One sentence on where spend stands, and the next one on what it means. */
export function budgetHeadline({ budget, status }: BudgetResponse): Headline {
  const { day, month } = status;
  if (budget === null) {
    return {
      tone: "none",
      title: "No budget yet.",
      detail: `This month is heading for ${formatCost(month.midUsd)} and today for ${formatCost(day.midUsd)}. Set a limit and the SDK can warn, switch to cheaper models or stop calls once it is reached.`,
    };
  }

  const both = [month.limitUsd === null ? null : heading(month, "This month"), day.limitUsd === null ? null : heading(day, "today")]
    .filter((part): part is string => part !== null)
    .join("; ");
  if (status.period === null) {
    return { tone: "ok", title: "Spend is on track.", detail: `${both.charAt(0).toUpperCase()}${both.slice(1)}.` };
  }

  const name = NAME[status.period];
  const period = status[status.period];
  const limit = formatCost(period.limitUsd ?? 0);
  if (status.state === "exceeded") {
    return {
      tone: "exceeded",
      title: `${name.possessive} budget is used up.`,
      detail: `${formatCost(period.spentUsd)} spent against a ${limit} limit. Until ${name.until} the SDK ${POLICY_EFFECT[budget.policy]}.`,
    };
  }

  const share = spentShare(period) ?? 0;
  return {
    tone: "nearing",
    title: period.midUsd > (period.limitUsd ?? 0) ? `${name.title} is heading over its budget.` : `${name.title} has used ${share}% of its budget.`,
    detail:
      period.midUsd > (period.limitUsd ?? 0)
        ? `Expected to end at ${formatCost(period.midUsd)} against a ${limit} limit, with ${formatCost(period.spentUsd)} spent so far. Once spend reaches the limit, the SDK ${POLICY_EFFECT[budget.policy]}.`
        : `${formatCost(period.spentUsd)} of ${limit} spent, and expected to end at ${formatCost(period.midUsd)}. Once spend reaches the limit, the SDK ${POLICY_EFFECT[budget.policy]}.`,
  };
}

// --- The forecast cone ---------------------------------------------------------------------

/** One stop along a period: spend so far up to now, the forecast after it. "now" has both. */
export interface ConeStep {
  at: number;
  spent: number | null;
  low: number | null;
  mid: number | null;
  high: number | null;
  now: boolean;
}

/** Spend so far and then the forecast, in time order, with now as the step they share. */
export function coneSteps(period: BudgetPeriodStatus): ConeStep[] {
  const steps: ConeStep[] = period.actual.map((point) => ({
    at: Date.parse(point.at),
    spent: point.spentUsd,
    low: null,
    mid: null,
    high: null,
    now: false,
  }));
  for (const point of period.cone) {
    const at = Date.parse(point.at);
    const last = steps[steps.length - 1];
    if (last !== undefined && last.at === at) {
      Object.assign(last, { low: point.lowUsd, mid: point.midUsd, high: point.highUsd, now: true });
    } else if (last === undefined || at > last.at) {
      steps.push({ at, spent: null, low: point.lowUsd, mid: point.midUsd, high: point.highUsd, now: false });
    }
  }

  return steps;
}

/** The highest amount the chart has to show: the limit, the forecast's top or spend. */
export function coneMax(period: BudgetPeriodStatus): number {
  return Math.max(period.limitUsd ?? 0, period.highUsd, period.spentUsd, ...period.cone.map((p) => p.highUsd));
}

const UTC_STEP = new Intl.DateTimeFormat("en-US", {
  month: "short",
  day: "numeric",
  hour: "2-digit",
  minute: "2-digit",
  hourCycle: "h23",
  timeZone: "UTC",
});

/** A step's time: "Dec 6, 14:00 UTC". */
export function formatStepTime(at: number): string {
  return `${UTC_STEP.format(at)} UTC`;
}

/** A step in words, for its tooltip and for screen readers. */
export function describeStep(step: ConeStep): string {
  const when = step.now ? `Now, ${formatStepTime(step.at)}` : formatStepTime(step.at);
  if (step.spent !== null) {
    return `${when}: ${formatCost(step.spent)} spent`;
  }

  return `${when}: expected ${formatCost(step.mid ?? 0)}, likely ${formatCost(step.low ?? 0)} to ${formatCost(step.high ?? 0)}`;
}

/** Where spend stands once the budget is removed: the same spend and forecast, with no limits. */
export function withoutBudget({ status }: BudgetResponse): BudgetResponse {
  const free = (period: BudgetPeriodStatus): BudgetPeriodStatus => ({ ...period, limitUsd: null, state: "ok" });
  return { budget: null, status: { ...status, state: "ok", period: null, day: free(status.day), month: free(status.month) } };
}

const PERIOD_DATE: Readonly<Record<BudgetPeriod, Intl.DateTimeFormat>> = {
  day: new Intl.DateTimeFormat("en-US", { weekday: "long", month: "long", day: "numeric", timeZone: "UTC" }),
  month: new Intl.DateTimeFormat("en-US", { month: "long", year: "numeric", timeZone: "UTC" }),
};

/** The period's name on the calendar: "Sunday, December 6" or "December 2026". */
export function periodDate(period: BudgetPeriod, status: BudgetPeriodStatus): string {
  return PERIOD_DATE[period].format(Date.parse(status.start));
}

// --- What the guard did to a call -----------------------------------------------

/** The short mark on a span in the waterfall. */
export const GUARD_LABEL: Readonly<Record<GuardAction, string>> = {
  warn: "Over budget",
  downgrade: "Downgraded",
  block: "Blocked",
};

function guardCause(guard: SpanGuard): string {
  if (guard.reason === "unreachable") {
    return "Pulse could not be reached and the app treats that as a used-up budget";
  }

  return guard.period === "day"
    ? "the daily budget was used up"
    : guard.period === "month"
      ? "the monthly budget was used up"
      : "the budget was used up";
}

/**
 * What Budget Guard did to a call, in a sentence: "Budget Guard sent this call
 * to gpt-5-mini instead of gpt-4.1: the daily budget was used up."
 */
export function describeGuard(guard: SpanGuard, model: string | null): string {
  const cause = guardCause(guard);
  switch (guard.action) {
    case "downgrade":
      return guard.requestedModel !== null && model !== null
        ? `Budget Guard sent this call to ${model} instead of ${guard.requestedModel}: ${cause}.`
        : `Budget Guard sent this call to a cheaper model: ${cause}.`;
    case "block":
      return `Budget Guard stopped this call before it reached the model, and the SDK raised BudgetExceeded: ${cause}.`;
    case "warn":
      return `This call ran as asked, with a warning from Budget Guard: ${cause}.`;
  }
}
