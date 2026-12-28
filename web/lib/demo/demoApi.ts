/**
 * The dashboard API of the static demo: the same answers the real API gives
 * (docs/api/dashboard.md), computed in the browser from the simulator. There
 * is one project; its traffic is generated for any window on demand, so the
 * demo has thirty days of history and new traces arrive as the clock moves.
 * Nothing can be changed: writes fail with `demo_read_only`.
 */
import { ApiError } from "../api/client";
import type { PulseApi } from "../api/source";
import type {
  AlertEvent,
  AlertMetric,
  AlertsResponse,
  AskStatus,
  ApiKey,
  AuditCheck,
  AuditPage,
  Budget,
  BudgetResponse,
  CallStats,
  DeadLetterPage,
  ErrorDetail,
  ErrorGroup,
  ErrorList,
  ErrorPoint,
  ErrorQuery,
  ErrorSort,
  EvalPreview,
  EvalPreviewCall,
  EvalResult,
  EvalResults,
  EvalTally,
  JudgeUsage,
  RuleInput,
  EvaluatorsResponse,
  FeedbackMetrics,
  LatencyEstimate,
  Me,
  Member,
  MetricsInterval,
  MetricsPoint,
  MetricsQuery,
  ModelMetrics,
  ModelSeries,
  ModelSwap,
  ModelSwapQuery,
  PriceList,
  PrivacyMetrics,
  Project,
  PromptList,
  PromptPoint,
  PromptQuery,
  PromptRating,
  PromptReport,
  PromptSummary,
  PromptVersion,
  PromptVersionsQuery,
  ProviderKeys,
  ReplayInput,
  ReplayPreview,
  ReplayPrompt,
  ReplayResult,
  Session,
  SessionFilterQuery,
  SessionList,
  SessionQuery,
  SessionTotals,
  SessionTurn,
  SessionTurns,
  SessionTurnsQuery,
  Span,
  SpanContent,
  SpanKind,
  SpanStatus,
  Trace,
  TraceDetail,
  TraceExport,
  TraceFilterQuery,
  TraceList,
  TraceTotals,
  User,
  UserFilterQuery,
  UserList,
  UserQuery,
  UserSort,
  UserTotals,
} from "../api/types";
import { EVAL_RULES } from "../api/types";
import {
  addUpSpend,
  BUDGET_USD,
  cacheSavedUsd,
  DAY_MS,
  decodeSessionRef,
  DOWNGRADES,
  feedbackOf,
  findTrace,
  HOUR_MS,
  maskedCounts,
  MINUTE_MS,
  PRICES,
  SESSION_MINUTES,
  spanIdOf,
  stepContent,
  stepCost,
  traceIdOf,
  tracesInMinute,
  type PlanFeedback,
  type Step,
  type TracePlan,
} from "./simulator";
import { verifyChain, type ChainEntry } from "../audit";
import { MIN_CALLS_FOR_RATES } from "../alerts";
import { dayIsFinal, demoAlerts, evaluateRange, historyDays, incidentRanges, LONGEST_WINDOW, type WindowValue } from "./alerts";
import { auditEntryView, buildDemoChain } from "./audit";
import { evaluateBudget, historyStart } from "./budget";
import { demoDeadLetters } from "./deadLetters";
import { applies, DEMO_EVALUATORS, planResults, replyOf, ruleCheck, type Outcome } from "./evals";
import { countsOf, ERROR_ORDERS, failuresOf, groupOf, newestFailure, searchFrom, stepErrorId, type Failure } from "./errors";
import { isModelName, MAX_MODEL_LENGTH, MAX_SPAN_NAME_LENGTH, NO_REPLY, PREVIEW_CALLS, RECENT_DAYS, valueProblem } from "../evals";
import { simulateSwap, type SwapUsage } from "./modelSwap";
import { DEMO_PRICES, findPrice } from "./prices";
import { DEMO_NO_ANSWER, DEMO_PROVIDER_KEYS, demoOutputText, demoPrompt, simulateReplay } from "./replay";
import { modelProblem, promptProblem, readMaxTokens, REPLAY_PROVIDERS } from "../replay";

export const DEMO_PROJECT_ID = "demo";
export const DEMO_ORGANIZATION_ID = "demo";
const RETENTION_DAYS = 30;
const RETENTION_MS = RETENTION_DAYS * DAY_MS;
const MAX_WINDOW_MS = 92 * DAY_MS;
const CREATED_AT = "2026-10-01T09:00:00.000Z";

const PROJECT: Project = {
  id: DEMO_PROJECT_ID,
  organizationId: DEMO_ORGANIZATION_ID,
  name: "Support assistant",
  slug: "support-assistant",
  retentionDays: RETENTION_DAYS,
  createdAt: CREATED_AT,
};

/** The demo's visitor, also supplied up front so pages can be built as HTML (components/demo/DemoApiProvider.tsx). */
export const DEMO_ME: Me = {
  user: { id: "demo-visitor", login: "visitor", name: "Demo visitor", avatarUrl: null },
  organizations: [
    {
      id: DEMO_ORGANIZATION_ID,
      name: "Demo workspace",
      role: "owner",
      projects: [{ id: PROJECT.id, name: PROJECT.name, slug: PROJECT.slug, retentionDays: PROJECT.retentionDays }],
    },
  ],
};

/**
 * The demo project's budget: the simulated traffic costs a little under the
 * monthly limit, so the month's forecast runs close to it and busy days near
 * the daily one. Its audit entry is in ./audit.ts.
 */
export const DEMO_BUDGET: Budget = {
  monthlyUsd: BUDGET_USD.monthly,
  dailyUsd: BUDGET_USD.daily,
  policy: "downgrade",
  // The pairs the simulated app's SDK applies once the day's budget is used up.
  downgrades: Object.entries(DOWNGRADES).map(([from, to]) => ({ provider: PRICES[from]!.provider, from, to })),
  updatedAt: "2026-11-20T10:05:00.000Z",
};

const MEMBERS: Member[] = [
  { userId: "demo-visitor", login: "visitor", name: "Demo visitor", avatarUrl: null, role: "owner", joinedAt: CREATED_AT },
  { userId: "demo-lead", login: "support-lead", name: "Support lead", avatarUrl: null, role: "member", joinedAt: "2026-10-08T14:20:00.000Z" },
];

// --- Errors ---------------------------------------------------------------------

function readOnly(): never {
  throw new ApiError(403, "demo_read_only", "This demo is read-only. Run Pulse on your own machine to change things.");
}

function notFound(what: string): never {
  throw new ApiError(404, "not_found", `The ${what} does not exist.`);
}

function invalid(field: string, message: string): never {
  throw new ApiError(400, "validation_failed", message, { [field]: [message] });
}

function checkProject(projectId: string): void {
  if (projectId !== DEMO_PROJECT_ID) {
    notFound("project");
  }
}

// --- Time -----------------------------------------------------------------------

const iso = (ms: number) => new Date(ms).toISOString();

function parseTime(value: string, field: string): number {
  const ms = Date.parse(value);
  if (!Number.isFinite(ms)) {
    invalid(field, "Use an RFC 3339 time, such as 2026-12-02T11:00:00Z.");
  }

  return ms;
}

/** The query's window: by default the 24 hours (or `length`) before `to`, which defaults to now. */
function windowOf(query: { from?: string; to?: string }, now: number, length = DAY_MS): { from: number; to: number } {
  const to = query.to ? parseTime(query.to, "to") : now;
  const from = query.from ? parseTime(query.from, "from") : to - length;
  if (from >= to) {
    invalid("from", "The window must start before it ends.");
  }

  if (to - from > MAX_WINDOW_MS) {
    invalid("from", "The window can be at most 92 days long.");
  }

  return { from, to };
}

/** The step of a series over the window: what was asked for, or the finest that fits. */
function intervalOf(query: MetricsQuery, window: { from: number; to: number }): MetricsInterval {
  const interval = query.interval ?? defaultInterval(window.to - window.from);
  const step = INTERVAL_MS[interval];
  if (step === undefined) {
    invalid("interval", "Use 1m, 5m, 15m, 1h, 6h or 1d.");
  }

  if (Math.ceil((window.to - window.from) / step) > 500) {
    invalid("interval", "That is more than 500 points; choose a longer interval or a shorter window.");
  }

  return interval;
}

/** A trace exists once it has ended, until the project's retention removes it. */
function visible(plan: TracePlan, now: number): boolean {
  return plan.startMs + plan.durationMs <= now && plan.startMs >= now - RETENTION_MS;
}

/**
 * Long scans hand the main thread back every few milliseconds, so the page
 * stays responsive, and stop as soon as their request is aborted.
 */
function slicer(signal?: AbortSignal): () => Promise<void> {
  let last = performance.now();
  return async () => {
    if (performance.now() - last > 10) {
      await new Promise<void>((resolve) => {
        const channel = new MessageChannel();
        channel.port1.onmessage = () => {
          channel.port1.close();
          resolve();
        };
        channel.port2.postMessage(null);
      });
      last = performance.now();
    }

    signal?.throwIfAborted();
  };
}

/**
 * A tick before the simulator is asked for a minute's traces, with Budget
 * Guard's spend for that minute's day added up a slice at a time first.
 */
async function minuteTick(minute: number, tick: () => Promise<void>): Promise<void> {
  while (!addUpSpend(minute, 30)) {
    await tick();
  }

  await tick();
}

// --- Traces -----------------------------------------------------------------------

const round = (value: number, digits: number) => Math.round(value * 10 ** digits) / 10 ** digits;

const summaries = new WeakMap<TracePlan, Trace>();

/** What the customer thought of a trace's answer, once they have clicked. */
function ratingAt(plan: TracePlan, now: number): PlanFeedback | null {
  const feedback = feedbackOf(plan);
  return feedback === null || feedback.ratedMs > now ? null : feedback;
}

/** A trace as lists return it at `now`, with the rating it has by then. */
function summary(plan: TracePlan, now: number): Trace {
  const trace = wholeSummary(plan);
  return trace.feedback === null || Date.parse(trace.feedback.ratedAt) <= now ? trace : { ...trace, feedback: null };
}

/** A trace with the rating it will get, if any. A trace is `error` if any of its spans failed. */
function wholeSummary(plan: TracePlan): Trace {
  const cached = summaries.get(plan);
  if (cached !== undefined) {
    return cached;
  }

  let errorCount = 0;
  let inputTokens = 0;
  let outputTokens = 0;
  let cost = 0;
  const models = new Set<string>();
  for (const step of plan.steps) {
    errorCount += step.status === "error" ? 1 : 0;
    inputTokens += step.inputTokens ?? 0;
    outputTokens += step.outputTokens ?? 0;
    if (step.model !== null) {
      models.add(step.model);
      cost += stepCost(step);
    }
  }

  const feedback = feedbackOf(plan);
  const trace: Trace = {
    traceId: traceIdOf(plan),
    name: plan.name,
    startedAt: iso(plan.startMs),
    endedAt: iso(plan.startMs + plan.durationMs),
    durationMs: plan.durationMs,
    status: errorCount > 0 ? "error" : "ok",
    userRef: plan.userRef,
    sessionRef: plan.sessionRef,
    tags: plan.tags,
    spanCount: plan.steps.length,
    errorCount,
    inputTokens,
    outputTokens,
    costUsd: round(cost, 8),
    models: [...models].sort(),
    feedback: feedback === null ? null : { rating: feedback.rating, comment: feedback.comment, ratedAt: iso(feedback.ratedMs) },
  };
  summaries.set(plan, trace);
  return trace;
}

/** Newest first, then by trace id, so pages never repeat or skip a trace. */
function newestFirst(a: Trace, b: Trace): number {
  return Date.parse(b.startedAt) - Date.parse(a.startedAt) || (a.traceId < b.traceId ? 1 : a.traceId > b.traceId ? -1 : 0);
}

function cursorOf(trace: Trace): string {
  return `${Date.parse(trace.startedAt).toString(36)}-${trace.traceId}`;
}

function parseCursor(cursor: string): { startMs: number; traceId: string } {
  const match = /^([0-9a-z]{1,12})-([0-9a-f]{32})$/.exec(cursor);
  if (match === null) {
    invalid("cursor", "Use the nextCursor of the previous page.");
  }

  return { startMs: Number.parseInt(match[1]!, 36), traceId: match[2]! };
}

const nonEmpty = (value: string | undefined) => (value === undefined || value === "" ? undefined : value);

const MAX_COST_USD = 1_000_000;

/** The longest prompt name and version the API accepts. */
const MAX_PROMPT_NAME = 128;
const MAX_PROMPT_VERSION = 64;
const CONTROL = /\p{Cc}/u;

function matcher(query: TraceFilterQuery): (plan: TracePlan, trace: Trace) => boolean {
  const status = nonEmpty(query.status);
  if (status !== undefined && status !== "ok" && status !== "error") {
    invalid("status", "Use ok or error.");
  }

  const tags = (query.tags ?? []).filter((tag) => tag !== "");
  if (tags.length > 10) {
    invalid("tag", "Filter by at most 10 tags.");
  }

  const provider = nonEmpty(query.provider)?.toLowerCase();
  const model = nonEmpty(query.model);
  const prompt = nonEmpty(query.prompt);
  const promptVersion = nonEmpty(query.promptVersion);
  if (prompt !== undefined && (prompt.length > MAX_PROMPT_NAME || CONTROL.test(prompt))) {
    invalid("prompt", `At most ${MAX_PROMPT_NAME} characters, without control characters.`);
  }

  if (promptVersion !== undefined && (promptVersion.length > MAX_PROMPT_VERSION || CONTROL.test(promptVersion))) {
    invalid("promptVersion", `At most ${MAX_PROMPT_VERSION} characters, without control characters.`);
  }

  if (promptVersion !== undefined && prompt === undefined) {
    invalid("promptVersion", "A version belongs to a prompt; give prompt too.");
  }

  // Like the API: one call has to match the prompt together with the provider and the model.
  const madeWith = (step: TracePlan["steps"][number]) =>
    step.prompt !== null &&
    step.prompt.name === prompt &&
    (promptVersion === undefined || step.prompt.version === promptVersion) &&
    (provider === undefined || step.provider === provider) &&
    (model === undefined || step.model === model);
  const user = nonEmpty(query.user);
  const session = nonEmpty(query.session);
  const name = nonEmpty(query.name)?.toLowerCase();
  const minDuration = query.minDurationMs;
  if (minDuration !== undefined && (!Number.isInteger(minDuration) || minDuration < 0 || minDuration > MAX_WINDOW_MS)) {
    invalid("minDurationMs", `A whole number of milliseconds from 0 to ${MAX_WINDOW_MS}.`);
  }

  const minCost = query.minCostUsd;
  if (minCost !== undefined && (!Number.isFinite(minCost) || minCost < 0 || minCost > MAX_COST_USD)) {
    invalid("minCostUsd", "US dollars from 0 to 1000000, such as 0.05.");
  }

  const feedback = nonEmpty(query.feedback);
  if (feedback !== undefined && feedback !== "up" && feedback !== "down" && feedback !== "any" && feedback !== "comment") {
    invalid("feedback", "Use up, down, any or comment.");
  }

  const rated = (given: Trace["feedback"]) =>
    given !== null && (feedback === "any" || (feedback === "comment" ? given.comment !== null : given.rating === feedback));

  return (plan, trace) =>
    (status === undefined || trace.status === status) &&
    (provider === undefined || plan.steps.some((step) => step.provider === provider)) &&
    (model === undefined || trace.models.includes(model)) &&
    (prompt === undefined || plan.steps.some(madeWith)) &&
    tags.every((tag) => trace.tags.includes(tag)) &&
    (user === undefined || trace.userRef === user) &&
    (session === undefined || trace.sessionRef === session) &&
    (name === undefined || plan.name.toLowerCase().includes(name)) &&
    (minDuration === undefined || (trace.durationMs ?? -1) >= minDuration) &&
    (minCost === undefined || trace.costUsd >= minCost) &&
    (feedback === undefined || rated(trace.feedback));
}

/** Every trace that started in `[from, to)` and exists at `now`, newest minute first. */
function eachTrace(
  from: number,
  to: number,
  now: number,
  tick: () => Promise<void>,
  visit: (plan: TracePlan, trace: Trace) => void,
): Promise<void> {
  return eachPlan(from, to, now, tick, (plan) => visit(plan, summary(plan, now)));
}

/** The same traces, without adding each one up. */
async function eachPlan(
  from: number,
  to: number,
  now: number,
  tick: () => Promise<void>,
  visit: (plan: TracePlan) => void,
): Promise<void> {
  const start = Math.max(from, now - RETENTION_MS);
  const end = Math.min(to, now);
  for (let minute = Math.floor((end - 1) / MINUTE_MS); minute * MINUTE_MS + MINUTE_MS > start; minute--) {
    await minuteTick(minute, tick);
    for (const plan of tracesInMinute(minute)) {
      if (plan.startMs >= start && plan.startMs < end && visible(plan, now)) {
        visit(plan);
      }
    }
  }
}

const SPAN_KINDS: readonly SpanKind[] = ["llm", "tool", "retrieval", "chain", "agent"];

/** The trace a failure happened in. */
const planOf = (failure: Failure): TracePlan => tracesInMinute(failure.minute)[failure.index]!;

/** Failures per step of `stepMs`, only the steps that have any, oldest first. */
function errorSeries(failures: readonly Failure[], stepMs: number): ErrorPoint[] {
  const counts = new Map<number, number>();
  for (const failure of failures) {
    const at = Math.floor(failure.at / stepMs) * stepMs;
    counts.set(at, (counts.get(at) ?? 0) + 1);
  }

  return [...counts].sort(([a], [b]) => a - b).map(([at, errors]) => ({ at: iso(at), errors }));
}

/** Longest or costliest first, then by trace id, as the API orders them. */
function sortedBy(sort: "slowest" | "costliest"): (a: Trace, b: Trace) => number {
  const key = sort === "slowest" ? (t: Trace) => t.durationMs ?? -1 : (t: Trace) => t.costUsd;
  return (a, b) => key(b) - key(a) || (a.traceId < b.traceId ? 1 : a.traceId > b.traceId ? -1 : 0);
}

/** The exact percentile of sorted values, as PostgreSQL's percentile_cont gives it. */
function percentileOf(sorted: readonly number[], q: number): number | null {
  if (sorted.length === 0) {
    return null;
  }

  const position = q * (sorted.length - 1);
  const low = Math.floor(position);
  const high = Math.ceil(position);
  return round(sorted[low]! + (sorted[high]! - sorted[low]!) * (position - low), 2);
}

/** The spans depth-first, children by start time. */
function spansOf(plan: TracePlan): Span[] {
  const children = plan.steps.map(() => [] as number[]);
  for (const [index, step] of plan.steps.entries()) {
    if (step.parent >= 0) {
      children[step.parent]!.push(index);
    }
  }

  const spans: Span[] = [];
  const visit = (index: number, depth: number) => {
    const step = plan.steps[index]!;
    const startMs = plan.startMs + step.offsetMs;
    spans.push({
      spanId: spanIdOf(plan, index),
      parentSpanId: step.parent >= 0 ? spanIdOf(plan, step.parent) : null,
      depth,
      kind: step.kind,
      name: step.name,
      startedAt: iso(startMs),
      endedAt: iso(startMs + step.durationMs),
      durationMs: step.durationMs,
      status: step.status,
      errorMessage: step.errorMessage,
      provider: step.provider,
      model: step.model,
      inputTokens: step.inputTokens,
      outputTokens: step.outputTokens,
      costUsd: step.model === null ? null : stepCost(step),
      cacheReadTokens: step.cacheReadTokens,
      cacheWriteTokens: step.cacheWriteTokens,
      cacheSavedUsd: cacheSavedUsd(step),
      firstTokenMs: step.firstTokenMs,
      guard:
        step.guard === null
          ? null
          : { action: step.guard.action, reason: "exceeded", period: "day", requestedModel: step.guard.requestedModel },
      prompt: step.prompt === null ? null : { name: step.prompt.name, version: step.prompt.version },
      errorId: stepErrorId(plan, index),
    });
    const order = children[index]!.sort((a, b) => plan.steps[a]!.offsetMs - plan.steps[b]!.offsetMs || a - b);
    for (const child of order) {
      visit(child, depth + 1);
    }
  };
  visit(0, 0);
  return spans;
}

// --- Sessions -----------------------------------------------------------------------

/** Every trace of a session starts in the same stretch, so sessions are grouped one stretch at a time. */
const STRETCH_MS = SESSION_MINUTES * MINUTE_MS;

/** No trace runs this long, its customer's rating included, so nothing about a stretch changes this long after it. */
const SETTLE_MS = 10 * MINUTE_MS;

/** The most turns of a session one page holds, as in the API. */
const TURN_PAGE = 50;

/** The most characters of a turn's text, as in the API. */
const MAX_TURN_TEXT = 2_000;

const MAX_REF = 256;

/** What some traces of one user add up to: those of a session, or a user's outside any. */
type Activity = Omit<Session, "sessionRef">;

/** What starts within one stretch of a demo day. */
interface Stretch {
  sessions: Session[];
  /** The traces that name no session, added up for each user. */
  alone: Activity[];
}

/** The totals of traces that share a user, as those of a demo session do. */
function addUp(traces: readonly Trace[]): Activity {
  let startMs = Infinity;
  let endMs = 0;
  const totals = { traces: traces.length, errorTraces: 0, inputTokens: 0, outputTokens: 0, costUsd: 0, ratedUp: 0, ratedDown: 0 };
  for (const trace of traces) {
    startMs = Math.min(startMs, Date.parse(trace.startedAt));
    endMs = Math.max(endMs, Date.parse(trace.endedAt ?? trace.startedAt));
    totals.errorTraces += trace.status === "error" ? 1 : 0;
    totals.inputTokens += trace.inputTokens;
    totals.outputTokens += trace.outputTokens;
    totals.costUsd += trace.costUsd;
    totals.ratedUp += trace.feedback?.rating === "up" ? 1 : 0;
    totals.ratedDown += trace.feedback?.rating === "down" ? 1 : 0;
  }

  return {
    userRef: traces[0]!.userRef,
    startedAt: iso(startMs),
    endedAt: iso(endMs),
    durationMs: endMs - startMs,
    ...totals,
    costUsd: round(totals.costUsd, 8),
  };
}

const groupSession = (sessionRef: string, traces: readonly Trace[]): Session => ({ sessionRef, ...addUp(traces) });

const compareText = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

type SessionPlace = Pick<Session, "endedAt" | "sessionRef">;

/** Latest activity first, then by ref, as the API orders them. */
function latestFirst(a: SessionPlace, b: SessionPlace): number {
  return Date.parse(b.endedAt) - Date.parse(a.endedAt) || compareText(b.sessionRef, a.sessionRef);
}

/** The filters that the lists of sessions and of users share, once they are valid. */
function groupFilter(query: SessionFilterQuery | UserFilterQuery): { status: SpanStatus | undefined; user: string | undefined } {
  const status = nonEmpty(query.status);
  if (status !== undefined && status !== "ok" && status !== "error") {
    invalid("status", "Use ok or error.");
  }

  const user = nonEmpty(query.user);
  if (user !== undefined && (user.length > MAX_REF || CONTROL.test(user))) {
    invalid("user", `At most ${MAX_REF} characters, without control characters.`);
  }

  return { status, user };
}

function sessionMatcher(query: SessionFilterQuery): (session: Session) => boolean {
  const { status, user } = groupFilter(query);

  // A session has one user here, so its traces match a user when it does.
  return (session) =>
    (user === undefined || session.userRef === user) &&
    (status === undefined || (session.errorTraces > 0) === (status === "error"));
}

/** Where a list of sessions or users goes on: the last activity and the ref of the last one shown. */
function activityCursorOf(at: string, ref: string): string {
  return `${Date.parse(at).toString(36)}-${ref}`;
}

function parseActivityCursor(cursor: string): { at: string; ref: string } {
  const match = /^([0-9a-z]{1,9})-([a-z]{4}_[0-9a-z]{1,12})$/.exec(cursor);
  if (match === null) {
    invalid("cursor", "Use the nextCursor of the previous page.");
  }

  return { at: iso(Number.parseInt(match[1]!, 36)), ref: match[2]! };
}

function parseSessionCursor(cursor: string): SessionPlace {
  const { at, ref } = parseActivityCursor(cursor);
  return { endedAt: at, sessionRef: ref };
}

type UserPlace = Pick<User, "lastSeenAt" | "userRef">;

/** Last seen first, then by ref, as the API orders them. */
function lastSeenFirst(a: UserPlace, b: UserPlace): number {
  return Date.parse(b.lastSeenAt) - Date.parse(a.lastSeenAt) || compareText(b.userRef, a.userRef);
}

/** The orders of the user list, each settled by the latest activity. */
const USER_ORDERS: Readonly<Record<UserSort, (a: User, b: User) => number>> = {
  costliest: (a, b) => b.costUsd - a.costUsd || lastSeenFirst(a, b),
  busiest: (a, b) => b.traces - a.traces || lastSeenFirst(a, b),
  failing: (a, b) => b.errorTraces - a.errorTraces || lastSeenFirst(a, b),
  recent: lastSeenFirst,
};

/** Adds to its user what a session, or their traces outside any, add up to. */
function addToUser(users: Map<string, User>, activity: Activity, sessions: number): void {
  if (activity.userRef === null) {
    return;
  }

  const user = users.get(activity.userRef);
  if (user === undefined) {
    const { userRef, startedAt, endedAt, traces, errorTraces, inputTokens, outputTokens, costUsd, ratedUp, ratedDown } = activity;
    users.set(userRef, {
      userRef,
      firstSeenAt: startedAt,
      lastSeenAt: endedAt,
      sessions,
      traces,
      errorTraces,
      inputTokens,
      outputTokens,
      costUsd,
      ratedUp,
      ratedDown,
    });
    return;
  }

  user.firstSeenAt = Date.parse(activity.startedAt) < Date.parse(user.firstSeenAt) ? activity.startedAt : user.firstSeenAt;
  user.lastSeenAt = Date.parse(activity.endedAt) > Date.parse(user.lastSeenAt) ? activity.endedAt : user.lastSeenAt;
  user.sessions += sessions;
  user.traces += activity.traces;
  user.errorTraces += activity.errorTraces;
  user.inputTokens += activity.inputTokens;
  user.outputTokens += activity.outputTokens;
  user.costUsd += activity.costUsd;
  user.ratedUp += activity.ratedUp;
  user.ratedDown += activity.ratedDown;
}

function shorten(text: string | null): string | null {
  const trimmed = text?.trim() ?? "";
  if (trimmed === "") {
    return null;
  }

  return trimmed.length <= MAX_TURN_TEXT ? trimmed : `${trimmed.slice(0, MAX_TURN_TEXT - 1)}…`;
}

/** What was asked and answered in a trace, read as the API reads it: the ticket, and the last model call's text. */
function turnOf(plan: TracePlan, now: number): SessionTurn {
  const { ticket } = stepContent(plan, 0).input as { ticket: string };
  let last = -1;
  plan.steps.forEach((step, index) => {
    if (step.kind === "llm" && (last < 0 || endOf(step) >= endOf(plan.steps[last]!))) {
      last = index;
    }
  });
  const answer = last < 0 || plan.steps[last]!.status === "error" ? null : demoOutputText(stepContent(plan, last).output);
  return { trace: summary(plan, now), asked: shorten(ticket), answered: shorten(answer) };
}

const endOf = (step: Step) => step.offsetMs + step.durationMs;

/** The most traces one export holds, as in the API. */
const EXPORT_LIMIT = 10_000;

/** One line of an export, with the fields in the API's order (docs/decisions/0031). */
function exportLine(plan: TracePlan, content: boolean, now: number): object {
  const trace = summary(plan, now);
  const indexOf = new Map(plan.steps.map((_, index) => [spanIdOf(plan, index), index]));
  return {
    traceId: trace.traceId,
    name: trace.name,
    startedAt: trace.startedAt,
    endedAt: trace.endedAt,
    status: trace.status,
    userRef: trace.userRef,
    sessionRef: trace.sessionRef,
    tags: trace.tags,
    metadata: plan.metadata,
    spanCount: trace.spanCount,
    errorCount: trace.errorCount,
    inputTokens: trace.inputTokens,
    outputTokens: trace.outputTokens,
    costUsd: trace.costUsd,
    feedback:
      trace.feedback === null
        ? null
        : { rating: trace.feedback.rating, ratedAt: trace.feedback.ratedAt, ...(content ? { comment: trace.feedback.comment } : {}) },
    spans: spansOf(plan).map((span) => {
      const captured = stepContent(plan, indexOf.get(span.spanId)!);
      return {
        spanId: span.spanId,
        parentSpanId: span.parentSpanId,
        kind: span.kind,
        name: span.name,
        startedAt: span.startedAt,
        endedAt: span.endedAt,
        status: span.status,
        errorMessage: span.errorMessage,
        provider: span.provider,
        model: span.model,
        inputTokens: span.inputTokens,
        outputTokens: span.outputTokens,
        costUsd: span.costUsd,
        cacheReadTokens: span.cacheReadTokens,
        cacheWriteTokens: span.cacheWriteTokens,
        cacheSavedUsd: span.cacheSavedUsd,
        firstTokenMs: span.firstTokenMs,
        attributes: Object.keys(captured.attributes).length > 0 ? captured.attributes : null,
        ...(content ? { input: captured.input, output: captured.output } : {}),
      };
    }),
  };
}

// --- Metrics ------------------------------------------------------------------------

export const INTERVAL_MS: Readonly<Record<MetricsInterval, number>> = {
  "1m": MINUTE_MS,
  "5m": 5 * MINUTE_MS,
  "15m": 15 * MINUTE_MS,
  "1h": HOUR_MS,
  "6h": 6 * HOUR_MS,
  "1d": DAY_MS,
};

/** Latency histogram bins grow by this ratio, so a percentile read from them is within about 9 %. */
const BIN_RATIO = 1.18;
const BINS = 110;
const LOG_RATIO = Math.log(BIN_RATIO);

interface Acc {
  provider: string;
  calls: number;
  errors: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  cacheReadTokens: number;
  cacheWriteTokens: number;
  cacheSavedUsd: number;
  totalMs: number;
  bins: Uint32Array;
  /** The calls that streamed, and the same bins for their first tokens. */
  streamed: number;
  firstToken: Uint32Array;
}

/** Statistics per model (and "" for all models) of one bucket. */
type Bucket = Map<string, Acc>;

function emptyAcc(provider: string): Acc {
  return {
    provider,
    calls: 0,
    errors: 0,
    inputTokens: 0,
    outputTokens: 0,
    costUsd: 0,
    cacheReadTokens: 0,
    cacheWriteTokens: 0,
    cacheSavedUsd: 0,
    totalMs: 0,
    bins: new Uint32Array(BINS),
    streamed: 0,
    firstToken: new Uint32Array(BINS),
  };
}

function accOf(bucket: Bucket, key: string, provider: string): Acc {
  let acc = bucket.get(key);
  if (acc === undefined) {
    acc = emptyAcc(provider);
    bucket.set(key, acc);
  }

  return acc;
}

function mergeInto(target: Acc, source: Acc): void {
  target.calls += source.calls;
  target.errors += source.errors;
  target.inputTokens += source.inputTokens;
  target.outputTokens += source.outputTokens;
  target.costUsd += source.costUsd;
  target.cacheReadTokens += source.cacheReadTokens;
  target.cacheWriteTokens += source.cacheWriteTokens;
  target.cacheSavedUsd += source.cacheSavedUsd;
  target.totalMs += source.totalMs;
  target.streamed += source.streamed;
  for (let i = 0; i < BINS; i++) {
    target.bins[i]! += source.bins[i]!;
    target.firstToken[i]! += source.firstToken[i]!;
  }
}

function mergeBucket(target: Bucket, source: Bucket): void {
  for (const [key, acc] of source) {
    mergeInto(accOf(target, key, acc.provider), acc);
  }
}

/** The bin a time falls in. */
function binOf(ms: number): number {
  return Math.min(BINS - 1, Math.max(0, Math.floor(Math.log(Math.max(1, ms)) / LOG_RATIO)));
}

/** Counts one model call. */
function addCall(acc: Acc, step: Step, cost: number): void {
  acc.calls += 1;
  acc.errors += step.status === "error" ? 1 : 0;
  acc.inputTokens += step.inputTokens ?? 0;
  acc.outputTokens += step.outputTokens ?? 0;
  acc.costUsd += cost;
  acc.cacheReadTokens += step.cacheReadTokens ?? 0;
  acc.cacheWriteTokens += step.cacheWriteTokens ?? 0;
  acc.cacheSavedUsd += cacheSavedUsd(step) ?? 0;
  acc.totalMs += step.durationMs;
  acc.bins[binOf(step.durationMs)]! += 1;
  if (step.firstTokenMs !== null) {
    acc.streamed += 1;
    acc.firstToken[binOf(step.firstTokenMs)]! += 1;
  }
}

/** A percentile of the `count` calls in the bins; null without any. */
function percentile(bins: Uint32Array, count: number, q: number): number | null {
  if (count === 0) {
    return null;
  }

  const rank = Math.max(1, Math.ceil(q * count));
  let seen = 0;
  for (let i = 0; i < BINS; i++) {
    seen += bins[i]!;
    if (seen >= rank) {
      return round(BIN_RATIO ** (i + 0.5), 2);
    }
  }

  return null;
}

/**
 * A percentile placed within its bin by rank, as a histogram with finer bins
 * would read it: windows of a few hundred calls then differ by more than the
 * bin they fall in.
 */
function interpolatedPercentile(acc: Acc, q: number): number | null {
  const rank = Math.max(1, Math.ceil(q * acc.calls));
  let seen = 0;
  for (let i = 0; i < BINS; i++) {
    const count = acc.bins[i]!;
    if (seen + count >= rank) {
      return round(BIN_RATIO ** (i + (rank - seen - 0.5) / count), 2);
    }

    seen += count;
  }

  return null;
}

function statsOf(acc: Acc): CallStats {
  return {
    calls: acc.calls,
    errors: acc.errors,
    inputTokens: acc.inputTokens,
    outputTokens: acc.outputTokens,
    costUsd: round(acc.costUsd, 6),
    cacheReadTokens: acc.cacheReadTokens,
    cacheWriteTokens: acc.cacheWriteTokens,
    cacheSavedUsd: round(acc.cacheSavedUsd, 6),
    avgMs: acc.calls === 0 ? null : round(acc.totalMs / acc.calls, 2),
    p50Ms: percentile(acc.bins, acc.calls, 0.5),
    p95Ms: percentile(acc.bins, acc.calls, 0.95),
    streamedCalls: acc.streamed,
    firstTokenP50Ms: percentile(acc.firstToken, acc.streamed, 0.5),
    firstTokenP95Ms: percentile(acc.firstToken, acc.streamed, 0.95),
  };
}

/**
 * Adds the model calls that started in [the minute of `from`, `to`) to their
 * buckets. Calls are counted once their trace has ended, like the traces list.
 */
async function collect(
  from: number,
  to: number,
  now: number,
  bucketMs: number,
  into: Map<number, Bucket>,
  tick: () => Promise<void>,
): Promise<void> {
  const firstMinute = Math.floor(from / MINUTE_MS);
  const lastMinute = Math.ceil(to / MINUTE_MS);
  // A call can start a little after its trace, so traces from just before the window count too.
  for (let minute = firstMinute - 3; minute < lastMinute; minute++) {
    await minuteTick(minute, tick);
    for (const plan of tracesInMinute(minute)) {
      if (!visible(plan, now)) {
        continue;
      }

      for (const step of plan.steps) {
        if (step.kind !== "llm" || step.model === null || step.provider === null) {
          continue;
        }

        const called = Math.floor((plan.startMs + step.offsetMs) / MINUTE_MS);
        if (called < firstMinute || called * MINUTE_MS >= to) {
          continue;
        }

        const at = Math.floor((called * MINUTE_MS) / bucketMs) * bucketMs;
        let bucket = into.get(at);
        if (bucket === undefined) {
          bucket = new Map();
          into.set(at, bucket);
        }

        const cost = stepCost(step);
        addCall(accOf(bucket, "", ""), step, cost);
        addCall(accOf(bucket, step.model, step.provider), step, cost);
      }
    }
  }
}

/**
 * A rule's metric over whole minutes of the per-minute calls from `first` to
 * `last`, as the workers read it from the minute rollups. Running totals make
 * each window a subtraction, so a range's hundreds of windows stay quick.
 */
function windowValue(calls: Map<number, Bucket>, first: number, last: number): WindowValue {
  const n = last - first + 1;
  const count = new Float64Array(n + 1);
  const errors = new Float64Array(n + 1);
  const cost = new Float64Array(n + 1);
  const bins = new Uint32Array((n + 1) * BINS);
  for (let i = 0; i < n; i++) {
    const all = calls.get((first + i) * MINUTE_MS)?.get("");
    count[i + 1] = count[i]! + (all?.calls ?? 0);
    errors[i + 1] = errors[i]! + (all?.errors ?? 0);
    cost[i + 1] = cost[i]! + (all?.costUsd ?? 0);
    for (let b = 0; b < BINS; b++) {
      bins[(i + 1) * BINS + b] = bins[i * BINS + b]! + (all?.bins[b] ?? 0);
    }
  }

  const window = emptyAcc("");
  return (metric: AlertMetric, from: number, to: number) => {
    const a = Math.max(from, first) - first;
    const z = Math.max(a, Math.min(to, last) - first + 1);
    window.calls = count[z]! - count[a]!;
    switch (metric) {
      case "calls":
        return window.calls;
      case "cost":
        return round(cost[z]! - cost[a]!, 6);
      case "error_rate":
        return window.calls < MIN_CALLS_FOR_RATES ? null : round((100 * (errors[z]! - errors[a]!)) / window.calls, 2);
      case "p95_latency":
        if (window.calls < MIN_CALLS_FOR_RATES) {
          return null;
        }

        for (let b = 0; b < BINS; b++) {
          window.bins[b] = bins[z * BINS + b]! - bins[a * BINS + b]!;
        }

        return interpolatedPercentile(window, 0.95);
    }
  };
}

/** The finest interval with at most 200 points. */
export function defaultInterval(windowMs: number): MetricsInterval {
  const order: MetricsInterval[] = ["1m", "5m", "15m", "1h", "6h", "1d"];
  return order.find((interval) => Math.ceil(windowMs / INTERVAL_MS[interval]) <= 200) ?? "1d";
}

// --- Privacy Shield ---------------------------------------------------------------------

/** Masked counts of one hour, as the API keeps them: span name, then kind, then values and spans. */
type PrivacyHour = Map<string, Map<string, { masked: number; spans: number }>>;

const PRIVACY_PREFIX = "pulse.privacy.";
const PRIVACY_LENGTH_MS = 7 * DAY_MS;

/** The steps of what the API counts per hour: masked values, prompts and ratings. */
const HOURLY_INTERVALS: readonly MetricsInterval[] = ["1h", "6h", "1d"];

/** Adds what was masked in the spans that started in [from, to) to their hours, once their trace has ended. */
async function collectPrivacy(
  from: number,
  to: number,
  now: number,
  into: Map<number, PrivacyHour>,
  tick: () => Promise<void>,
): Promise<void> {
  // A span can start a little after its trace, so traces from just before the window count too.
  for (let minute = Math.floor(from / MINUTE_MS) - 3; minute < Math.ceil(to / MINUTE_MS); minute++) {
    await minuteTick(minute, tick);
    for (const plan of tracesInMinute(minute)) {
      if (!visible(plan, now)) {
        continue;
      }

      plan.steps.forEach((step, index) => {
        const started = plan.startMs + step.offsetMs;
        const counts = Object.entries(maskedCounts(plan, index));
        if (counts.length === 0 || started < from || started >= to) {
          return;
        }

        const hourStart = Math.floor(started / HOUR_MS) * HOUR_MS;
        let hour = into.get(hourStart);
        if (hour === undefined) {
          hour = new Map();
          into.set(hourStart, hour);
        }

        let kinds = hour.get(step.name);
        if (kinds === undefined) {
          kinds = new Map();
          hour.set(step.name, kinds);
        }

        for (const [key, count] of counts) {
          const kind = key.slice(PRIVACY_PREFIX.length);
          const total = kinds.get(kind) ?? { masked: 0, spans: 0 };
          total.masked += count;
          total.spans += 1;
          kinds.set(kind, total);
        }
      });
    }
  }
}

const byCountThenName = <T extends { masked: number }>([a, x]: [string, T], [b, y]: [string, T]) =>
  y.masked - x.masked || (a < b ? -1 : a > b ? 1 : 0);

// --- Prompt versions ----------------------------------------------------------------------

/** How many answers people rated up and down. */
interface Ratings {
  up: number;
  down: number;
}

/** The calls made with prompts in one hour, as the API keeps them, and what evaluators and people thought of them. */
interface PromptHour {
  /** By prompt, version ("" for none) and model. */
  calls: Map<string, Acc>;
  /** By prompt, version and evaluator. */
  evals: Map<string, { passed: number; checked: number }>;
  /** By prompt and version: a rated trace counts once for each version it called, at its first call. */
  ratings: Map<string, Ratings>;
}

const PROMPT_LENGTH_MS = 7 * DAY_MS;
/** The window ratings cover when none is given, as in the API. */
const FEEDBACK_LENGTH_MS = 7 * DAY_MS;
const MAX_PROMPTS = 50;
const MAX_PROMPT_VERSIONS = 20;
/** Joins the parts of a key: no prompt, version, model or evaluator id holds it. */
const SEP = "\u0000";

function promptHourAt(into: Map<number, PromptHour>, started: number): PromptHour {
  const start = Math.floor(started / HOUR_MS) * HOUR_MS;
  let hour = into.get(start);
  if (hour === undefined) {
    hour = { calls: new Map(), evals: new Map(), ratings: new Map() };
    into.set(start, hour);
  }

  return hour;
}

/**
 * Adds the model calls made with a prompt that started in [from, to), and the
 * evaluators' verdicts on them, to their hours, once their trace has ended.
 */
async function collectPrompts(
  from: number,
  to: number,
  now: number,
  into: Map<number, PromptHour>,
  tick: () => Promise<void>,
): Promise<void> {
  // A call can start a little after its trace, so traces from just before the window count too.
  for (let minute = Math.floor(from / MINUTE_MS) - 3; minute < Math.ceil(to / MINUTE_MS); minute++) {
    await minuteTick(minute, tick);
    for (const plan of tracesInMinute(minute)) {
      if (!visible(plan, now) || !plan.steps.some((step) => step.prompt !== null)) {
        continue;
      }

      const feedback = ratingAt(plan, now);
      const rated = new Set<string>();
      for (const step of plan.steps) {
        if (step.prompt === null || step.model === null || step.provider === null) {
          continue;
        }

        const started = plan.startMs + step.offsetMs;
        const version = [step.prompt.name, step.prompt.version ?? ""].join(SEP);
        // Its calls can fall on both sides of an hour; the trace still counts once.
        const first = !rated.has(version);
        rated.add(version);
        if (started < from || started >= to) {
          continue;
        }

        const hour = promptHourAt(into, started);
        addCall(accOf(hour.calls, [version, step.model].join(SEP), step.provider), step, stepCost(step));
        if (feedback !== null && first) {
          const ratings = hour.ratings.get(version) ?? { up: 0, down: 0 };
          ratings[feedback.rating] += 1;
          hour.ratings.set(version, ratings);
        }
      }

      for (const result of planResults(plan)) {
        const prompt = plan.steps[result.index]!.prompt;
        if (prompt === null || result.startMs < from || result.startMs >= to) {
          continue;
        }

        const evals = promptHourAt(into, result.startMs).evals;
        const key = [prompt.name, prompt.version ?? "", result.evaluator.id].join(SEP);
        const tally = evals.get(key) ?? { passed: 0, checked: 0 };
        tally.checked += 1;
        tally.passed += result.passed ? 1 : 0;
        evals.set(key, tally);
      }
    }
  }
}

/** One version's calls over the hours read. */
interface VersionAcc {
  acc: Acc;
  models: Set<string>;
  first: number;
  last: number;
}

const byText = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

/** Every call is priced in the demo, so the cost per call divides by all of them. */
function perCall(acc: Acc): number | null {
  return acc.calls === 0 ? null : round(acc.costUsd / acc.calls, 8);
}

function promptVersionOf(version: string, v: VersionAcc): PromptVersion {
  const stats = statsOf(v.acc);
  return {
    version: version === "" ? null : version,
    calls: stats.calls,
    pricedCalls: stats.calls,
    errors: stats.errors,
    inputTokens: stats.inputTokens,
    outputTokens: stats.outputTokens,
    costUsd: stats.costUsd,
    costPerCallUsd: perCall(v.acc),
    avgMs: stats.avgMs,
    p50Ms: stats.p50Ms,
    p95Ms: stats.p95Ms,
    models: [...v.models].sort(byText),
    firstSeen: iso(v.first),
    lastSeen: iso(v.last),
  };
}

function promptPointOf(at: number, acc: Acc): PromptPoint {
  const stats = statsOf(acc);
  return {
    at: iso(at),
    calls: stats.calls,
    errors: stats.errors,
    inputTokens: stats.inputTokens,
    outputTokens: stats.outputTokens,
    costUsd: stats.costUsd,
    costPerCallUsd: perCall(acc),
    avgMs: stats.avgMs,
    p50Ms: stats.p50Ms,
    p95Ms: stats.p95Ms,
  };
}

/**
 * The prompts of some hours (or only the one named `only`), ranked as the API
 * ranks them: the most used first, each with its most recently used versions.
 */
function promptSummaries(hours: readonly (readonly [number, PromptHour])[], only?: string): PromptSummary[] {
  const byName = new Map<string, Map<string, VersionAcc>>();
  for (const [start, hour] of hours) {
    for (const [key, acc] of hour.calls) {
      const [name, version, model] = key.split(SEP) as [string, string, string];
      if (only !== undefined && name !== only) {
        continue;
      }

      let versions = byName.get(name);
      if (versions === undefined) {
        versions = new Map();
        byName.set(name, versions);
      }

      let v = versions.get(version);
      if (v === undefined) {
        v = { acc: emptyAcc(""), models: new Set(), first: start, last: start };
        versions.set(version, v);
      }

      mergeInto(v.acc, acc);
      v.models.add(model);
      v.first = Math.min(v.first, start);
      v.last = Math.max(v.last, start);
    }
  }

  return [...byName.entries()]
    .map(([name, versions]) => {
      const total = emptyAcc("");
      for (const v of versions.values()) {
        mergeInto(total, v.acc);
      }

      return { name, versions, total };
    })
    .sort((a, b) => b.total.calls - a.total.calls || byText(a.name, b.name))
    .slice(0, MAX_PROMPTS)
    .map(({ name, versions, total }) => ({
      name,
      calls: total.calls,
      errors: total.errors,
      costUsd: round(total.costUsd, 6),
      versionCount: versions.size,
      versions: [...versions.entries()]
        .sort(([a, x], [b, y]) => y.last - x.last || y.first - x.first || byText(b, a))
        .slice(0, MAX_PROMPT_VERSIONS)
        .map(([version, v]) => promptVersionOf(version, v)),
    }));
}

// --- Model swap -------------------------------------------------------------------------

/** A simulation covers at most this much, like the API's. */
const MAX_SWAP_MS = 31 * DAY_MS;
const SWAP_LENGTH_MS = 30 * DAY_MS;

/**
 * Model calls for the Model Swap Simulator: tokens and cost per day, feature
 * and user of each model (keyed `kind, group, provider, model`), and each
 * model's latency.
 */
interface SwapCalls {
  usage: Map<string, SwapUsage & { kind: "day" | "feature" | "user" }>;
  latency: Bucket;
}

const emptySwapCalls = (): SwapCalls => ({ usage: new Map(), latency: new Map() });

function addUsage(calls: SwapCalls, kind: "day" | "feature" | "user", key: string, step: Step, cost: number): void {
  const id = `${kind}\u0000${key}\u0000${step.provider}\u0000${step.model}`;
  let usage = calls.usage.get(id);
  if (usage === undefined) {
    usage = {
      kind,
      key,
      provider: step.provider!,
      model: step.model!,
      calls: 0,
      inputTokens: 0,
      outputTokens: 0,
      cacheReadTokens: 0,
      cacheWriteTokens: 0,
      costUsd: 0,
    };
    calls.usage.set(id, usage);
  }

  usage.calls += 1;
  usage.inputTokens += step.inputTokens ?? 0;
  usage.outputTokens += step.outputTokens ?? 0;
  usage.cacheReadTokens += step.cacheReadTokens ?? 0;
  usage.cacheWriteTokens += step.cacheWriteTokens ?? 0;
  usage.costUsd += cost;
}

function mergeSwapCalls(target: SwapCalls, source: SwapCalls): void {
  for (const [id, usage] of source.usage) {
    const into = target.usage.get(id);
    if (into === undefined) {
      target.usage.set(id, { ...usage });
    } else {
      into.calls += usage.calls;
      into.inputTokens += usage.inputTokens;
      into.outputTokens += usage.outputTokens;
      into.cacheReadTokens += usage.cacheReadTokens;
      into.cacheWriteTokens += usage.cacheWriteTokens;
      into.costUsd += usage.costUsd;
    }
  }

  mergeBucket(target.latency, source.latency);
}

/** Adds the model calls that started in [from, to), once their trace has ended. */
async function collectSwap(from: number, to: number, now: number, into: SwapCalls, tick: () => Promise<void>): Promise<void> {
  // A call can start a little after its trace, so traces from just before the window count too.
  for (let minute = Math.floor(from / MINUTE_MS) - 3; minute < Math.ceil(to / MINUTE_MS); minute++) {
    await minuteTick(minute, tick);
    for (const plan of tracesInMinute(minute)) {
      if (!visible(plan, now)) {
        continue;
      }

      for (const step of plan.steps) {
        if (step.kind !== "llm" || step.model === null || step.provider === null) {
          continue;
        }

        const startMs = plan.startMs + step.offsetMs;
        if (startMs < from || startMs >= to) {
          continue;
        }

        const cost = stepCost(step);
        addCall(accOf(into.latency, step.model, step.provider), step, cost);
        if (step.inputTokens !== null || step.outputTokens !== null) {
          addUsage(into, "day", iso(Math.floor(startMs / DAY_MS) * DAY_MS).slice(0, 10), step, cost);
          addUsage(into, "feature", plan.name, step, cost);
          addUsage(into, "user", plan.userRef, step, cost);
        }
      }
    }
  }
}

function latencyOf(accs: readonly Acc[]): LatencyEstimate {
  const merged = emptyAcc("");
  for (const acc of accs) {
    mergeInto(merged, acc);
  }

  return { calls: merged.calls, p50Ms: percentile(merged.bins, merged.calls, 0.5), p95Ms: percentile(merged.bins, merged.calls, 0.95) };
}

// --- Evals ------------------------------------------------------------------------------

/** The evaluator list's window: 1 to 30 whole UTC days, today included, as the API reads `days`. */
function evalWindow(days: number | undefined, now: number): { days: number; from: number; today: number } {
  const window = days ?? 7;
  if (!Number.isInteger(window) || window < 1 || window > 30) {
    invalid("days", "From 1 to 30.");
  }

  const today = Math.floor(now / DAY_MS) * DAY_MS;
  return { days: window, from: today - (window - 1) * DAY_MS, today };
}

/** A rule to preview, checked as the API checks an evaluator's settings. */
function previewCheck(input: RuleInput): (reply: string) => Outcome {
  if (!EVAL_RULES.includes(input.rule)) {
    invalid("rule", "Use contains, not_contains, matches, json or max_length.");
  }

  const problem =
    input.rule === "json" ? (input.value === null ? undefined : "The json rule takes no value.") : valueProblem(input.rule, input.value ?? "");
  if (problem !== undefined) {
    invalid("value", problem);
  }

  if (input.spanName !== null && (input.spanName.length === 0 || input.spanName.length > MAX_SPAN_NAME_LENGTH)) {
    invalid("spanName", `The span name is 1 to ${MAX_SPAN_NAME_LENGTH} characters.`);
  }

  if (input.model !== null && !isModelName(input.model)) {
    invalid("model", `The model is 1 to ${MAX_MODEL_LENGTH} visible ASCII characters.`);
  }

  try {
    return ruleCheck(input.rule, input.value);
  } catch (error) {
    invalid("value", `The pattern does not compile: ${error instanceof Error ? error.message : String(error)}`);
  }
}

/** One UTC day of the evaluators' tallies and the judges' usage. */
interface EvalDay {
  tallies: EvalTally[];
  usage: JudgeUsage[];
}

/** Newest first, as the API orders calls and results. */
function newestCall(a: { startMs: number; spanId: string }, b: { startMs: number; spanId: string }): number {
  return b.startMs - a.startMs || (a.spanId < b.spanId ? 1 : a.spanId > b.spanId ? -1 : 0);
}

// --- The API ----------------------------------------------------------------------------

export interface DemoOptions {
  /** The clock, in epoch milliseconds; tests pass a fixed one. */
  now?: () => number;
  /** Waits while a simulated replay "runs"; tests pass one that does not wait. */
  wait?: (ms: number, signal?: AbortSignal) => Promise<void>;
}

/** A pause that ends early, with the abort's reason, when the request is aborted. */
function pause(ms: number, signal?: AbortSignal): Promise<void> {
  return new Promise<void>((resolve, reject) => {
    signal?.throwIfAborted();
    const timer = setTimeout(() => {
      signal?.removeEventListener("abort", stop);
      resolve();
    }, ms);
    const stop = () => {
      clearTimeout(timer);
      reject(signal?.reason instanceof Error ? signal.reason : new DOMException("Aborted", "AbortError"));
    };
    signal?.addEventListener("abort", stop, { once: true });
  });
}

export function createDemoApi(options: DemoOptions = {}): PulseApi {
  const clock = options.now ?? Date.now;
  const wait = options.wait ?? pause;
  // Hours whose calls can no longer change, summarised once.
  const hours = new Map<number, Bucket>();
  // The same for whole days, for the Model Swap Simulator.
  const swapDays = new Map<number, SwapCalls>();
  // Masked counts of hours that can no longer change, for the Privacy Shield page.
  const privacyHours = new Map<number, PrivacyHour>();
  // Calls made with prompts, and the verdicts on them, of hours that can no longer change.
  const promptHours = new Map<number, PromptHour>();
  // The ratings of answers given in hours that nobody rates any more.
  const ratedHours = new Map<number, Ratings & { comments: number }>();
  /** The sessions of each settled stretch, by its start. */
  const stretches = new Map<number, Stretch>();
  // The failures of hours that can no longer change, and when each error was first seen.
  const failureHours = new Map<number, Failure[]>();
  const firstSeen = new Map<string, number>();
  // The alert firings of days whose incidents are over, evaluated once.
  const alertDays = new Map<number, AlertEvent[]>();
  // The evaluators' tallies and the judges' usage of days that are over.
  const evalDays = new Map<number, EvalDay>();
  // The audit chain, hashed once.
  let auditChain: Promise<ChainEntry[]> | null = null;
  const chain = () => (auditChain ??= buildDemoChain(DEMO_ORGANIZATION_ID, DEMO_PROJECT_ID));

  async function hourSummary(start: number, now: number, tick: () => Promise<void>): Promise<Bucket> {
    const cached = hours.get(start);
    if (cached !== undefined) {
      return cached;
    }

    const into = new Map<number, Bucket>();
    await collect(start, start + HOUR_MS, now, HOUR_MS, into, tick);
    const bucket = into.get(start) ?? new Map<string, Acc>();
    hours.set(start, bucket);
    return bucket;
  }

  async function privacyHour(start: number, now: number, tick: () => Promise<void>): Promise<PrivacyHour> {
    const cached = privacyHours.get(start);
    if (cached !== undefined) {
      return cached;
    }

    const into = new Map<number, PrivacyHour>();
    await collectPrivacy(start, start + HOUR_MS, now, into, tick);
    const hour = into.get(start) ?? new Map();
    privacyHours.set(start, hour);
    return hour;
  }

  /** Like the API: the hours that start inside the window, each counted whole; settled ones are summarised once. */
  async function promptHoursIn(window: { from: number; to: number }, now: number, tick: () => Promise<void>) {
    const read: (readonly [number, PromptHour])[] = [];
    const oldest = Math.ceil((now - RETENTION_MS) / HOUR_MS) * HOUR_MS;
    for (let start = Math.max(Math.ceil(window.from / HOUR_MS) * HOUR_MS, oldest); start < Math.min(window.to, now); start += HOUR_MS) {
      let hour = promptHours.get(start);
      if (hour === undefined) {
        const into = new Map<number, PromptHour>();
        await collectPrompts(start, start + HOUR_MS, now, into, tick);
        hour = into.get(start) ?? { calls: new Map(), evals: new Map(), ratings: new Map() };
        if (start + HOUR_MS + 10 * MINUTE_MS <= now) {
          promptHours.set(start, hour);
        }
      }

      read.push([start, hour]);
    }

    return read;
  }

  /** Adds up the traces that started in [from, to), by session, or by user when they name none. */
  async function stretchOf(from: number, to: number, now: number, tick: () => Promise<void>): Promise<Stretch> {
    const bySession = new Map<string, Trace[]>();
    const byUser = new Map<string, Trace[]>();
    await eachTrace(from, to, now, tick, (_, trace) => {
      const groups = trace.sessionRef === null ? byUser : bySession;
      const ref = trace.sessionRef ?? trace.userRef;
      if (ref !== null) {
        const traces = groups.get(ref);
        if (traces === undefined) {
          groups.set(ref, [trace]);
        } else {
          traces.push(trace);
        }
      }
    });
    return {
      sessions: [...bySession].map(([sessionRef, traces]) => groupSession(sessionRef, traces)),
      alone: [...byUser.values()].map(addUp),
    };
  }

  /** Visits the stretches of the window, newest first, until `visit` returns false; settled ones are added up once. */
  async function eachStretch(
    window: { from: number; to: number },
    now: number,
    tick: () => Promise<void>,
    visit: (stretch: Stretch, start: number) => boolean,
  ): Promise<void> {
    const from = Math.max(window.from, now - RETENTION_MS);
    const to = Math.min(window.to, now);
    for (let start = Math.floor((to - 1) / STRETCH_MS) * STRETCH_MS; start + STRETCH_MS > from; start -= STRETCH_MS) {
      await tick();
      const whole = start >= from && start + STRETCH_MS <= to && start + STRETCH_MS + SETTLE_MS <= now;
      let stretch = whole ? stretches.get(start) : undefined;
      if (stretch === undefined) {
        stretch = await stretchOf(Math.max(from, start), Math.min(to, start + STRETCH_MS), now, tick);
        if (whole) {
          stretches.set(start, stretch);
        }
      }

      if (!visit(stretch, start)) {
        return;
      }
    }
  }

  /** The users of the window's traces that match, each added up over the whole window. */
  async function usersIn(query: UserFilterQuery, now: number, signal?: AbortSignal): Promise<User[]> {
    const { status, user } = groupFilter(query);
    const users = new Map<string, User>();
    await eachStretch(windowOf(query, now), now, slicer(signal), ({ sessions, alone }) => {
      for (const session of sessions) {
        if (user === undefined || session.userRef === user) {
          addToUser(users, session, 1);
        }
      }

      for (const activity of alone) {
        if (user === undefined || activity.userRef === user) {
          addToUser(users, activity, 0);
        }
      }

      return true;
    });
    return [...users.values()]
      .filter((u) => status === undefined || (u.errorTraces > 0) === (status === "error"))
      .map((u) => ({ ...u, costUsd: round(u.costUsd, 8) }));
  }

  /** The failures of the traces that started in one hour, in no order. */
  async function failuresInHour(start: number, now: number, tick: () => Promise<void>): Promise<Failure[]> {
    const cached = failureHours.get(start);
    if (cached !== undefined) {
      return cached;
    }

    const failures: Failure[] = [];
    await eachPlan(start, start + HOUR_MS, now, tick, (plan) => failures.push(...failuresOf(plan)));
    if (start + HOUR_MS + 10 * MINUTE_MS <= now && start >= now - RETENTION_MS) {
      failureHours.set(start, failures);
    }

    return failures;
  }

  /** The window's failures. A step can start a little after its trace, so traces from just before the window count too. */
  async function failuresIn(window: { from: number; to: number }, now: number, tick: () => Promise<void>): Promise<Failure[]> {
    const found: Failure[] = [];
    const from = Math.max(window.from, now - RETENTION_MS);
    const to = Math.min(window.to, now);
    for (let start = Math.floor((from - 5 * MINUTE_MS) / HOUR_MS) * HOUR_MS; start < to; start += HOUR_MS) {
      found.push(...(await failuresInHour(start, now, tick)).filter((f) => f.at >= from && f.at < to));
    }

    return found;
  }

  /** When an error first happened, over everything the demo keeps, and `upTo` at the latest. */
  async function firstSeenAt(errorId: string, name: string, message: string | null, upTo: number, now: number, tick: () => Promise<void>) {
    const oldest = now - RETENTION_MS;
    const known = firstSeen.get(errorId);
    if (known !== undefined && known >= oldest) {
      return Math.min(known, upTo);
    }

    for (let start = Math.floor(searchFrom(name, message, oldest, now) / HOUR_MS) * HOUR_MS; start <= upTo; start += HOUR_MS) {
      const times = (await failuresInHour(start, now, tick)).filter((f) => f.errorId === errorId && f.at >= oldest).map((f) => f.at);
      if (times.length > 0) {
        const first = Math.min(...times);
        firstSeen.set(errorId, first);
        return first;
      }
    }

    return upTo;
  }

  /** The errors of a window by id, each with its failures there. */
  async function errorsIn(
    window: { from: number; to: number },
    matches: (failure: Failure, plan: TracePlan) => boolean,
    now: number,
    tick: () => Promise<void>,
  ): Promise<{ failures: Failure[]; groups: ErrorGroup[] }> {
    const byId = new Map<string, Failure[]>();
    const failures = (await failuresIn(window, now, tick)).filter((failure) => matches(failure, planOf(failure)));
    for (const failure of failures) {
      const same = byId.get(failure.errorId);
      if (same === undefined) {
        byId.set(failure.errorId, [failure]);
      } else {
        same.push(failure);
      }
    }

    const knowsNew = window.from > now - RETENTION_MS;
    const groups: ErrorGroup[] = [];
    for (const [id, same] of byId) {
      const sample = planOf(same[0]!).steps[same[0]!.step]!;
      const earliest = same.reduce((min, failure) => Math.min(min, failure.at), Infinity);
      const first = await firstSeenAt(id, sample.name, sample.errorMessage, earliest, now, tick);
      groups.push(groupOf(same, window, first, knowsNew, planOf));
    }

    return { failures, groups };
  }

  /** Model calls per minute over the minutes [first, last]. */
  async function minutes(first: number, last: number, now: number, tick: () => Promise<void>): Promise<Map<number, Bucket>> {
    const into = new Map<number, Bucket>();
    await collect(first * MINUTE_MS, (last + 1) * MINUTE_MS, now, MINUTE_MS, into, tick);
    return into;
  }

  async function swapDay(start: number, now: number, tick: () => Promise<void>): Promise<SwapCalls> {
    const cached = swapDays.get(start);
    if (cached !== undefined) {
      return cached;
    }

    const calls = emptySwapCalls();
    await collectSwap(start, start + DAY_MS, now, calls, tick);
    swapDays.set(start, calls);
    return calls;
  }

  /**
   * The demo evaluators' passes and checks on the calls that started on one UTC
   * day, by evaluator and model, and what each judge spent grading them.
   */
  async function evalDay(start: number, now: number, tick: () => Promise<void>): Promise<EvalDay> {
    const cached = evalDays.get(start);
    if (cached !== undefined) {
      return cached;
    }

    const day = iso(start).slice(0, 10);
    const counts = new Map<string, EvalTally>();
    const spent = new Map<string, JudgeUsage>();
    // A call can start a little after its trace, so traces from just before the day count too.
    for (let minute = Math.floor(start / MINUTE_MS) - 3; minute < Math.ceil(Math.min(start + DAY_MS, now) / MINUTE_MS); minute++) {
      await minuteTick(minute, tick);
      for (const plan of tracesInMinute(minute)) {
        if (!visible(plan, now)) {
          continue;
        }

        for (const result of planResults(plan)) {
          if (result.startMs < start || result.startMs >= start + DAY_MS) {
            continue;
          }

          const model = plan.steps[result.index]!.model;
          const key = `${result.evaluator.id}|${model ?? ""}`;
          const tally = counts.get(key) ?? { evaluatorId: result.evaluator.id, day, model, passed: 0, checked: 0 };
          tally.checked += 1;
          tally.passed += result.passed ? 1 : 0;
          counts.set(key, tally);
          if (result.judged !== null) {
            const usage = spent.get(result.evaluator.id) ?? {
              evaluatorId: result.evaluator.id,
              day,
              calls: 0,
              inputTokens: 0,
              outputTokens: 0,
              costUsd: 0,
              unpriced: 0,
            };
            usage.calls += 1;
            usage.inputTokens += result.judged.inputTokens;
            usage.outputTokens += result.judged.outputTokens;
            usage.costUsd = Math.round((usage.costUsd + result.judged.costUsd) * 1e8) / 1e8;
            spent.set(result.evaluator.id, usage);
          }
        }
      }
    }

    const evaluated: EvalDay = { tallies: [...counts.values()], usage: [...spent.values()] };
    // Every trace that started on the day has ended a few minutes after it.
    if (start + DAY_MS + 5 * MINUTE_MS <= now) {
      evalDays.set(start, evaluated);
    }

    return evaluated;
  }

  async function evalTallies(window: { days: number; today: number }, now: number, tick: () => Promise<void>): Promise<EvalDay> {
    const all: EvalDay = { tallies: [], usage: [] };
    for (let i = window.days - 1; i >= 0; i--) {
      const { tallies, usage } = await evalDay(window.today - i * DAY_MS, now, tick);
      all.tallies.push(...tallies);
      all.usage.push(...usage);
    }

    return all;
  }

  const begin = (signal?: AbortSignal) => {
    signal?.throwIfAborted();
    return clock();
  };

  /** A visible span of the demo project and what it recorded, or a 404 like the API's. */
  function recordedSpan(projectId: string, traceId: string, spanId: string, now: number) {
    checkProject(projectId);
    const plan = findTrace(traceId);
    if (plan === null || !visible(plan, now)) {
      notFound("trace");
    }

    const index = plan.steps.findIndex((_, i) => spanIdOf(plan, i) === spanId);
    const span = spansOf(plan).find((candidate) => candidate.spanId === spanId);
    if (index < 0 || span === undefined) {
      notFound("span");
    }

    return { span, content: stepContent(plan, index) };
  }

  return {
    async me(signal) {
      begin(signal);
      return DEMO_ME;
    },
    async providers(signal) {
      begin(signal);
      return { github: false };
    },
    async signOut() {},

    createOrganization: async () => readOnly(),
    renameOrganization: async () => readOnly(),
    async members(organizationId, signal) {
      begin(signal);
      if (organizationId !== DEMO_ORGANIZATION_ID) {
        notFound("organisation");
      }

      return MEMBERS;
    },
    addMember: async () => readOnly(),
    changeRole: async () => readOnly(),
    removeMember: async () => readOnly(),
    async audit(organizationId, query, signal): Promise<AuditPage> {
      begin(signal);
      if (organizationId !== DEMO_ORGANIZATION_ID) {
        notFound("organisation");
      }

      const before = query.before;
      if (before !== undefined && (!Number.isSafeInteger(before) || before < 1)) {
        invalid("before", "One whole number from 1 to 9223372036854775807.");
      }

      const limit = query.limit ?? 50;
      if (!Number.isInteger(limit) || limit < 1 || limit > 100) {
        invalid("limit", "One whole number from 1 to 100.");
      }

      const entries = await chain();
      signal?.throwIfAborted();
      const items = entries.filter((e) => before === undefined || e.seq < before).reverse().slice(0, limit);
      const last = items.at(-1);
      return {
        items: items.map(auditEntryView),
        nextBefore: items.length === limit && last !== undefined && last.seq > 1 ? last.seq : null,
      };
    },
    async verifyAudit(organizationId, signal): Promise<AuditCheck> {
      const now = begin(signal);
      if (organizationId !== DEMO_ORGANIZATION_ID) {
        notFound("organisation");
      }

      const entries = await chain();
      const last = entries.at(-1);
      const head = last === undefined ? null : { seq: last.seq, hash: last.hash };
      const { entries: intact, broken } = await verifyChain(entries, head);
      signal?.throwIfAborted();
      const brokenEntry = broken === null ? undefined : entries.find((e) => e.seq === broken.seq);
      return {
        intact: broken === null,
        entries: intact,
        head,
        broken: broken === null ? null : { ...broken, entry: brokenEntry === undefined ? null : auditEntryView(brokenEntry) },
        checkedAt: iso(now),
      };
    },

    async projects(organizationId, signal) {
      begin(signal);
      if (organizationId !== DEMO_ORGANIZATION_ID) {
        notFound("organisation");
      }

      return [PROJECT];
    },
    createProject: async () => readOnly(),
    async project(projectId, signal) {
      begin(signal);
      checkProject(projectId);
      return PROJECT;
    },
    updateProject: async () => readOnly(),

    async keys(projectId, signal) {
      const now = begin(signal);
      checkProject(projectId);
      const keys: ApiKey[] = [
        { id: "key-production", name: "Production", prefix: "x7k2m4q6ab", createdAt: "2026-10-01T09:02:14.000Z", lastUsedAt: iso(now - (now % 4_000)), revokedAt: null },
        { id: "key-staging", name: "Staging", prefix: "c3n5w5t2rd", createdAt: "2026-10-02T10:30:00.000Z", lastUsedAt: iso(now - (now % HOUR_MS)), revokedAt: null },
        { id: "key-laptop", name: "Old laptop", prefix: "h6p4y2z7kf", createdAt: "2026-10-01T09:05:40.000Z", lastUsedAt: "2026-11-02T16:45:00.000Z", revokedAt: "2026-11-03T08:10:00.000Z" },
      ];
      return keys;
    },
    createKey: async () => readOnly(),
    revokeKey: async () => readOnly(),
    deleteProject: async () => readOnly(),

    async deadLetters(projectId, before, signal): Promise<DeadLetterPage> {
      const now = begin(signal);
      checkProject(projectId);
      const page = demoDeadLetters(now);
      // All of the demo's failed batches fit on the first page.
      return before === undefined ? page : { ...page, items: [] };
    },
    retryDeadLetters: async () => readOnly(),
    deleteDeadLetters: async () => readOnly(),

    async traces(projectId, query, signal): Promise<TraceList> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const limit = query.limit ?? 50;
      if (!Number.isInteger(limit) || limit < 1 || limit > 100) {
        invalid("limit", "Use a whole number from 1 to 100.");
      }

      const sort = nonEmpty(query.sort) ?? "newest";
      if (sort !== "newest" && sort !== "slowest" && sort !== "costliest") {
        invalid("sort", "Use newest, slowest or costliest.");
      }

      if (sort !== "newest" && query.cursor) {
        invalid("cursor", "Only the newest-first order has further pages; a sorted list is the top of its window.");
      }

      const after = query.cursor ? parseCursor(query.cursor) : null;
      const matches = matcher(query);
      const tick = slicer(signal);
      if (sort !== "newest") {
        // The top of the whole window, kept short while scanning.
        const order = sortedBy(sort);
        let top: Trace[] = [];
        await eachTrace(window.from, window.to, now, tick, (plan, trace) => {
          if (matches(plan, trace)) {
            top.push(trace);
            if (top.length > 4 * limit) {
              top = top.sort(order).slice(0, limit);
            }
          }
        });
        return { items: top.sort(order).slice(0, limit), nextCursor: null };
      }

      const from = Math.max(window.from, now - RETENTION_MS);
      const to = Math.min(window.to, now);
      const items: Trace[] = [];
      for (let minute = Math.floor((to - 1) / MINUTE_MS); minute * MINUTE_MS + MINUTE_MS > from && items.length <= limit; minute--) {
        await minuteTick(minute, tick);
        const found: Trace[] = [];
        for (const plan of tracesInMinute(minute)) {
          if (plan.startMs < from || plan.startMs >= to || !visible(plan, now)) {
            continue;
          }

          const trace = summary(plan, now);
          if (
            after !== null &&
            (plan.startMs > after.startMs || (plan.startMs === after.startMs && trace.traceId >= after.traceId))
          ) {
            continue;
          }

          if (matches(plan, trace)) {
            found.push(trace);
          }
        }

        items.push(...found.sort(newestFirst));
      }

      const page = items.slice(0, limit);
      return { items: page, nextCursor: items.length > limit ? cursorOf(page[page.length - 1]!) : null };
    },

    async traceTotals(projectId, query, signal): Promise<TraceTotals> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const matches = matcher(query);
      const totals = { traces: 0, errorTraces: 0, inputTokens: 0, outputTokens: 0, costUsd: 0 };
      const durations: number[] = [];
      await eachTrace(window.from, window.to, now, slicer(signal), (plan, trace) => {
        if (!matches(plan, trace)) {
          return;
        }

        totals.traces += 1;
        totals.errorTraces += trace.status === "error" ? 1 : 0;
        totals.inputTokens += trace.inputTokens;
        totals.outputTokens += trace.outputTokens;
        totals.costUsd += trace.costUsd;
        if (trace.durationMs !== null) {
          durations.push(trace.durationMs);
        }
      });

      durations.sort((a, b) => a - b);
      return {
        from: iso(window.from),
        to: iso(window.to),
        ...totals,
        costUsd: round(totals.costUsd, 8),
        p50Ms: percentileOf(durations, 0.5),
        p95Ms: percentileOf(durations, 0.95),
      };
    },

    async sessions(projectId, query: SessionQuery, signal): Promise<SessionList> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const limit = query.limit ?? 50;
      if (!Number.isInteger(limit) || limit < 1 || limit > 100) {
        invalid("limit", "Use a whole number from 1 to 100.");
      }

      const sort = nonEmpty(query.sort) ?? "recent";
      if (sort !== "recent" && sort !== "busiest" && sort !== "costliest") {
        invalid("sort", "Use recent, busiest or costliest.");
      }

      if (sort !== "recent" && query.cursor) {
        invalid("cursor", "Only the recent order has further pages; the others are the top of their window.");
      }

      const after = query.cursor ? parseSessionCursor(query.cursor) : null;
      const matches = sessionMatcher(query);
      const order =
        sort === "recent"
          ? latestFirst
          : (a: Session, b: Session) => (sort === "busiest" ? b.traces - a.traces : b.costUsd - a.costUsd) || latestFirst(a, b);
      let found: Session[] = [];
      await eachStretch(window, now, slicer(signal), ({ sessions }, start) => {
        found.push(...sessions.filter((session) => matches(session) && (after === null || latestFirst(session, after) > 0)));
        found = found.sort(order).slice(0, limit + 1);
        // Older stretches cannot reach the page once it is full of sessions that ended after all of theirs.
        return sort !== "recent" || found.length <= limit || Date.parse(found[limit]!.endedAt) < start + SETTLE_MS;
      });

      const items = found.slice(0, limit);
      const last = items.at(-1);
      return {
        items,
        nextCursor: sort === "recent" && found.length > limit && last ? activityCursorOf(last.endedAt, last.sessionRef) : null,
      };
    },

    async sessionTotals(projectId, query, signal): Promise<SessionTotals> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const matches = sessionMatcher(query);
      const totals = { sessions: 0, errorSessions: 0, traces: 0, inputTokens: 0, outputTokens: 0, costUsd: 0 };
      await eachStretch(window, now, slicer(signal), ({ sessions }) => {
        for (const session of sessions) {
          if (matches(session)) {
            totals.sessions += 1;
            totals.errorSessions += session.errorTraces > 0 ? 1 : 0;
            totals.traces += session.traces;
            totals.inputTokens += session.inputTokens;
            totals.outputTokens += session.outputTokens;
            totals.costUsd += session.costUsd;
          }
        }

        return true;
      });
      return { from: iso(window.from), to: iso(window.to), ...totals, costUsd: round(totals.costUsd, 8) };
    },

    async users(projectId, query: UserQuery, signal): Promise<UserList> {
      const now = begin(signal);
      checkProject(projectId);
      const limit = query.limit ?? 50;
      if (!Number.isInteger(limit) || limit < 1 || limit > 100) {
        invalid("limit", "Use a whole number from 1 to 100.");
      }

      const sort = nonEmpty(query.sort) ?? "costliest";
      if (!Object.hasOwn(USER_ORDERS, sort)) {
        invalid("sort", "Use costliest, busiest, failing or recent.");
      }

      if (sort !== "recent" && query.cursor) {
        invalid("cursor", "Only the recent order has further pages; the others are the top of their window.");
      }

      const cursor = query.cursor ? parseActivityCursor(query.cursor) : null;
      const after = cursor === null ? null : { lastSeenAt: cursor.at, userRef: cursor.ref };
      const found = (await usersIn(query, now, signal))
        .filter((user) => after === null || lastSeenFirst(user, after) > 0)
        .sort(USER_ORDERS[sort as UserSort]);
      const items = found.slice(0, limit);
      const last = items.at(-1);
      return {
        items,
        nextCursor: sort === "recent" && found.length > limit && last ? activityCursorOf(last.lastSeenAt, last.userRef) : null,
      };
    },

    async userTotals(projectId, query, signal): Promise<UserTotals> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const users = (await usersIn(query, now, signal)).sort(USER_ORDERS.costliest);
      const sum = (of: (user: User) => number, over: readonly User[] = users) => over.reduce((total, user) => total + of(user), 0);
      const topUsers = Math.ceil(users.length / 10);
      return {
        from: iso(window.from),
        to: iso(window.to),
        users: users.length,
        errorUsers: users.filter((u) => u.errorTraces > 0).length,
        traces: sum((u) => u.traces),
        inputTokens: sum((u) => u.inputTokens),
        outputTokens: sum((u) => u.outputTokens),
        costUsd: round(sum((u) => u.costUsd), 8),
        topUsers,
        topCostUsd: round(sum((u) => u.costUsd, users.slice(0, topUsers)), 8),
        unnamedTraces: 0,
      };
    },

    async sessionTurns(projectId, query: SessionTurnsQuery, signal): Promise<SessionTurns> {
      const now = begin(signal);
      checkProject(projectId);
      const sessionRef = nonEmpty(query.session);
      if (sessionRef === undefined || sessionRef.length > MAX_REF || CONTROL.test(sessionRef)) {
        invalid("session", "Name the session, as the session list returns it.");
      }

      const window = windowOf(query, now, MAX_WINDOW_MS);
      const after = query.cursor ? parseCursor(query.cursor) : null;
      const stretch = decodeSessionRef(sessionRef)?.stretch;
      const plans: TracePlan[] = [];
      if (stretch !== undefined) {
        const start = stretch * STRETCH_MS;
        await eachTrace(Math.max(window.from, start), Math.min(window.to, start + STRETCH_MS), now, slicer(signal), (plan) => {
          if (plan.sessionRef === sessionRef) {
            plans.push(plan);
          }
        });
      }

      if (plans.length === 0) {
        notFound("session");
      }

      plans.sort((a, b) => newestFirst(wholeSummary(b), wholeSummary(a)));
      const session = groupSession(sessionRef, plans.map((plan) => summary(plan, now)).reverse());
      const rest = plans.filter(
        (plan) => after === null || plan.startMs > after.startMs || (plan.startMs === after.startMs && traceIdOf(plan) > after.traceId),
      );
      const page = rest.slice(0, TURN_PAGE);
      return {
        session,
        turns: page.map((plan) => turnOf(plan, now)),
        nextCursor: rest.length > TURN_PAGE ? cursorOf(wholeSummary(page[page.length - 1]!)) : null,
      };
    },

    async exportTraces(projectId, query, signal): Promise<TraceExport> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const matches = matcher(query);
      const found: TracePlan[] = [];
      await eachTrace(window.from, window.to, now, slicer(signal), (plan, trace) => {
        if (matches(plan, trace)) {
          found.push(plan);
        }
      });

      // Oldest first, then by trace id, as the API writes them.
      found.sort((a, b) => newestFirst(wholeSummary(b), wholeSummary(a)));
      const chosen = found.slice(0, EXPORT_LIMIT);
      const tick = slicer(signal);
      const lines: string[] = [];
      for (const plan of chosen) {
        await tick();
        lines.push(`${JSON.stringify(exportLine(plan, query.content, now))}\n`);
      }

      const complete = found.length <= EXPORT_LIMIT;
      if (!complete) {
        lines.push(`${JSON.stringify({ next: cursorOf(wholeSummary(chosen[chosen.length - 1]!)) })}\n`);
      }

      // The API's file name: pulse-<slug>-<from>-<to>.jsonl, times as yyyyMMddTHHmm in UTC.
      const stamp = (ms: number) => iso(ms).slice(0, 16).replace(/[-:]/g, "");
      return {
        file: new Blob(lines, { type: "application/x-ndjson" }),
        fileName: `pulse-${PROJECT.slug}-${stamp(window.from)}-${stamp(window.to)}.jsonl`,
        traces: chosen.length,
        complete,
      };
    },

    async trace(projectId, traceId, _at, signal): Promise<TraceDetail> {
      const now = begin(signal);
      checkProject(projectId);
      const plan = findTrace(traceId);
      if (plan === null || !visible(plan, now)) {
        notFound("trace");
      }

      const evals = planResults(plan).map((result) => ({
        spanId: spanIdOf(plan, result.index),
        evaluatorId: result.evaluator.id,
        name: result.evaluator.name,
        passed: result.passed,
        reason: result.reason,
        evaluatedAt: iso(result.evaluatedAt),
      }));
      return { trace: summary(plan, now), metadata: plan.metadata, spans: spansOf(plan), truncated: false, evals };
    },

    async spanContent(projectId, traceId, spanId, _at, signal): Promise<SpanContent> {
      const now = begin(signal);
      checkProject(projectId);
      const plan = findTrace(traceId);
      if (plan === null || !visible(plan, now)) {
        notFound("trace");
      }

      const index = plan.steps.findIndex((_, i) => spanIdOf(plan, i) === spanId);
      if (index < 0) {
        notFound("span");
      }

      const content = stepContent(plan, index);
      return {
        spanId,
        input: content.input,
        output: content.output,
        attributes: Object.keys(content.attributes).length > 0 ? content.attributes : null,
      };
    },

    async errors(projectId, query: ErrorQuery, signal): Promise<ErrorList> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const interval = intervalOf(query, window);
      const kind = nonEmpty(query.kind);
      if (kind !== undefined && !SPAN_KINDS.includes(kind as SpanKind)) {
        invalid("kind", "Use llm, tool, retrieval, chain or agent.");
      }

      const sort = nonEmpty(query.sort) ?? "frequent";
      if (!Object.hasOwn(ERROR_ORDERS, sort)) {
        invalid("sort", "Use frequent, newest or recent.");
      }

      const limit = query.limit ?? 50;
      if (!Number.isInteger(limit) || limit < 1 || limit > 100) {
        invalid("limit", "Use a whole number from 1 to 100.");
      }

      const model = nonEmpty(query.model);
      const { failures, groups } = await errorsIn(
        window,
        (failure, plan) => (kind === undefined || plan.steps[failure.step]!.kind === kind) && (model === undefined || failure.model === model),
        now,
        slicer(signal),
      );
      return {
        from: iso(window.from),
        to: iso(window.to),
        interval,
        totals: {
          ...countsOf(failures),
          groups: groups.length,
          newGroups: window.from > now - RETENTION_MS ? groups.filter((g) => g.isNew).length : null,
        },
        series: errorSeries(failures, INTERVAL_MS[interval]),
        items: groups.sort(ERROR_ORDERS[sort as ErrorSort]).slice(0, limit),
      };
    },

    async error(projectId, errorId, query: MetricsQuery, signal): Promise<ErrorDetail> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const interval = intervalOf(query, window);
      const { failures, groups } = await errorsIn(window, (failure) => failure.errorId === errorId, now, slicer(signal));
      const error = groups[0];
      if (error === undefined) {
        notFound("error");
      }

      return {
        from: iso(window.from),
        to: iso(window.to),
        interval,
        error,
        series: errorSeries(failures, INTERVAL_MS[interval]),
        occurrences: [...failures].sort(newestFailure).slice(0, 50).map((failure) => {
          const plan = planOf(failure);
          return {
            traceId: traceIdOf(plan),
            spanId: spanIdOf(plan, failure.step),
            startedAt: iso(failure.at),
            message: plan.steps[failure.step]!.errorMessage,
            model: failure.model,
            traceName: plan.name,
            userRef: plan.userRef,
          };
        }),
      };
    },

    async modelMetrics(projectId, query: MetricsQuery, signal): Promise<ModelMetrics> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now);
      const interval = intervalOf(query, window);
      const intervalMs = INTERVAL_MS[interval];
      const tick = slicer(signal);
      const oldest = now - RETENTION_MS;
      const from = Math.max(window.from, oldest);
      const to = Math.min(window.to, now);
      const buckets = new Map<number, Bucket>();
      if (intervalMs < HOUR_MS) {
        await collect(from, to, now, intervalMs, buckets, tick);
      } else {
        // Whole hours that can no longer change come from their summaries; the edges are counted afresh.
        for (let cursor = from; cursor < to; ) {
          const hourStart = Math.floor(cursor / HOUR_MS) * HOUR_MS;
          const hourEnd = Math.min(hourStart + HOUR_MS, to);
          const settled = cursor === hourStart && hourEnd === hourStart + HOUR_MS && hourEnd + 10 * MINUTE_MS <= now;
          if (settled && hourStart - 5 * MINUTE_MS >= oldest) {
            const at = Math.floor(hourStart / intervalMs) * intervalMs;
            let bucket = buckets.get(at);
            if (bucket === undefined) {
              bucket = new Map();
              buckets.set(at, bucket);
            }

            mergeBucket(bucket, await hourSummary(hourStart, now, tick));
          } else {
            await collect(cursor, hourEnd, now, intervalMs, buckets, tick);
          }

          cursor = hourEnd;
        }
      }

      const ordered = [...buckets.entries()].filter(([, bucket]) => bucket.size > 0).sort(([a], [b]) => a - b);
      const totals = emptyAcc("");
      const perModel = new Map<string, Acc>();
      const series: MetricsPoint[] = [];
      for (const [at, bucket] of ordered) {
        for (const [key, acc] of bucket) {
          if (key === "") {
            mergeInto(totals, acc);
            series.push({ at: iso(at), stats: statsOf(acc) });
          } else {
            mergeInto(accOf(perModel, key, acc.provider), acc);
          }
        }
      }

      const models: ModelSeries[] = [...perModel.entries()]
        .sort(([a, x], [b, y]) => y.costUsd - x.costUsd || (a < b ? -1 : 1))
        .slice(0, 100)
        .map(([model, acc], rank) => ({
          provider: acc.provider,
          model,
          totals: statsOf(acc),
          series:
            rank < 8
              ? ordered.flatMap(([at, bucket]) => {
                  const modelAcc = bucket.get(model);
                  return modelAcc === undefined ? [] : [{ at: iso(at), stats: statsOf(modelAcc) }];
                })
              : [],
        }));

      return { from: iso(window.from), to: iso(window.to), interval, totals: statsOf(totals), series, models };
    },

    async privacyMetrics(projectId, query: MetricsQuery, signal): Promise<PrivacyMetrics> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now, PRIVACY_LENGTH_MS);
      const length = window.to - window.from;
      const interval = query.interval ?? HOURLY_INTERVALS.find((i) => Math.ceil(length / INTERVAL_MS[i]) <= 200) ?? "1d";
      if (!HOURLY_INTERVALS.includes(interval)) {
        invalid("interval", "Privacy counts are kept per hour; use 1h, 6h or 1d.");
      }

      const step = INTERVAL_MS[interval];
      if (Math.ceil(length / step) > 500) {
        invalid("interval", "That is more than 500 points; choose a longer interval or a shorter window.");
      }

      // Like the API: the hours that start inside the window, each counted whole.
      const tick = slicer(signal);
      const kinds = new Map<string, { masked: number; spans: number }>();
      const names = new Map<string, { masked: number; kinds: Map<string, number> }>();
      const buckets = new Map<number, Map<string, number>>();
      const oldest = Math.ceil((now - RETENTION_MS) / HOUR_MS) * HOUR_MS;
      for (let start = Math.max(Math.ceil(window.from / HOUR_MS) * HOUR_MS, oldest); start < Math.min(window.to, now); start += HOUR_MS) {
        let hour: PrivacyHour;
        if (start + HOUR_MS + 10 * MINUTE_MS <= now) {
          hour = await privacyHour(start, now, tick);
        } else {
          const into = new Map<number, PrivacyHour>();
          await collectPrivacy(start, start + HOUR_MS, now, into, tick);
          hour = into.get(start) ?? new Map();
        }

        const at = Math.floor(start / step) * step;
        for (const [name, perKind] of hour) {
          let named = names.get(name);
          if (named === undefined) {
            named = { masked: 0, kinds: new Map() };
            names.set(name, named);
          }

          let bucket = buckets.get(at);
          if (bucket === undefined) {
            bucket = new Map();
            buckets.set(at, bucket);
          }

          for (const [kind, count] of perKind) {
            const total = kinds.get(kind) ?? { masked: 0, spans: 0 };
            total.masked += count.masked;
            total.spans += count.spans;
            kinds.set(kind, total);
            named.masked += count.masked;
            named.kinds.set(kind, (named.kinds.get(kind) ?? 0) + count.masked);
            bucket.set(kind, (bucket.get(kind) ?? 0) + count.masked);
          }
        }
      }

      const listed = [...kinds.entries()].sort(byCountThenName).slice(0, 64);
      const charted = new Set(listed.slice(0, 8).map(([kind]) => kind));
      return {
        from: iso(window.from),
        to: iso(window.to),
        interval,
        masked: [...kinds.values()].reduce((sum, k) => sum + k.masked, 0),
        kinds: listed.map(([kind, k]) => ({ kind, masked: k.masked, spans: k.spans })),
        series: [...buckets.entries()]
          .sort(([a], [b]) => a - b)
          .map(([at, bucket]) => ({
            at: iso(at),
            masked: [...bucket.values()].reduce((sum, n) => sum + n, 0),
            kinds: Object.fromEntries([...bucket].filter(([kind]) => charted.has(kind))),
          })),
        spanNames: [...names.entries()]
          .sort(byCountThenName)
          .slice(0, 10)
          .map(([name, n]) => ({
            name,
            masked: n.masked,
            kinds: Object.fromEntries([...n.kinds].sort(([a, x], [b, y]) => y - x || (a < b ? -1 : 1))),
          })),
      };
    },

    async feedbackMetrics(projectId, query: MetricsQuery, signal): Promise<FeedbackMetrics> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now, FEEDBACK_LENGTH_MS);
      const length = window.to - window.from;
      const interval = query.interval ?? HOURLY_INTERVALS.find((i) => Math.ceil(length / INTERVAL_MS[i]) <= 200) ?? "1d";
      if (!HOURLY_INTERVALS.includes(interval)) {
        invalid("interval", "Ratings are counted per hour; use 1h, 6h, 1d.");
      }

      const step = INTERVAL_MS[interval];
      if (Math.ceil(length / step) > 500) {
        invalid("interval", "At most 500 points per series; choose a longer interval.");
      }

      // Like the API: by when the answer was given, not when it was rated.
      const tick = slicer(signal);
      const from = Math.max(window.from, now - RETENTION_MS);
      const to = Math.min(window.to, now);
      const total = { up: 0, down: 0, comments: 0 };
      const series = new Map<number, Ratings>();
      for (let start = Math.floor(from / HOUR_MS) * HOUR_MS; start < to; start += HOUR_MS) {
        const whole = start >= from && start + HOUR_MS <= to && start + HOUR_MS + SETTLE_MS <= now;
        let hour = whole ? ratedHours.get(start) : undefined;
        if (hour === undefined) {
          const counts = { up: 0, down: 0, comments: 0 };
          await eachPlan(Math.max(from, start), Math.min(to, start + HOUR_MS), now, tick, (plan) => {
            const feedback = ratingAt(plan, now);
            if (feedback !== null) {
              counts[feedback.rating] += 1;
              counts.comments += feedback.comment === null ? 0 : 1;
            }
          });
          hour = counts;
          if (whole) {
            ratedHours.set(start, hour);
          }
        }

        if (hour.up + hour.down > 0) {
          const at = Math.floor(start / step) * step;
          const bucket = series.get(at) ?? { up: 0, down: 0 };
          bucket.up += hour.up;
          bucket.down += hour.down;
          series.set(at, bucket);
          total.up += hour.up;
          total.down += hour.down;
          total.comments += hour.comments;
        }
      }

      return {
        from: iso(window.from),
        to: iso(window.to),
        interval,
        ...total,
        series: [...series].map(([at, ratings]) => ({ at: iso(at), ...ratings })),
      };
    },

    async prompts(projectId, query: PromptQuery, signal): Promise<PromptList> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now, PROMPT_LENGTH_MS);
      const hours = await promptHoursIn(window, now, slicer(signal));
      return { from: iso(window.from), to: iso(window.to), prompts: promptSummaries(hours) };
    },

    async promptVersions(projectId, query: PromptVersionsQuery, signal): Promise<PromptReport> {
      const now = begin(signal);
      checkProject(projectId);
      const name = nonEmpty(query.name);
      if (name === undefined) {
        invalid("name", "Give the prompt's name.");
      }

      if (name.length > MAX_PROMPT_NAME || CONTROL.test(name)) {
        invalid("name", `At most ${MAX_PROMPT_NAME} characters, without control characters.`);
      }

      const window = windowOf(query, now, PROMPT_LENGTH_MS);
      const length = window.to - window.from;
      const interval = query.interval ?? HOURLY_INTERVALS.find((i) => Math.ceil(length / INTERVAL_MS[i]) <= 200) ?? "1d";
      if (!HOURLY_INTERVALS.includes(interval)) {
        invalid("interval", "Prompt counts are kept per hour; use 1h, 6h or 1d.");
      }

      const step = INTERVAL_MS[interval];
      if (Math.ceil(length / step) > 500) {
        invalid("interval", "That is more than 500 points; choose a longer interval or a shorter window.");
      }

      const hours = await promptHoursIn(window, now, slicer(signal));
      const prompt = promptSummaries(hours, name)[0] ?? { name, calls: 0, errors: 0, costUsd: 0, versionCount: 0, versions: [] };
      const listed = prompt.versions.map((v) => v.version ?? "");
      // Buckets by start, as text keys, per listed version.
      const series = new Map(listed.map((version) => [version, new Map<string, Acc>()]));
      const tallies = new Map<string, Map<string, { passed: number; checked: number }>>();
      const ratings = new Map<string, Ratings>();
      for (const [start, hour] of hours) {
        const at = Math.floor(start / step) * step;
        for (const [key, acc] of hour.calls) {
          const [named, version] = key.split(SEP) as [string, string];
          const buckets = named === name ? series.get(version) : undefined;
          if (buckets !== undefined) {
            mergeInto(accOf(buckets, String(at), ""), acc);
          }
        }

        for (const [key, tally] of hour.evals) {
          const [named, version, evaluatorId] = key.split(SEP) as [string, string, string];
          if (named !== name || !series.has(version)) {
            continue;
          }

          let byVersion = tallies.get(evaluatorId);
          if (byVersion === undefined) {
            byVersion = new Map();
            tallies.set(evaluatorId, byVersion);
          }

          const total = byVersion.get(version) ?? { passed: 0, checked: 0 };
          total.passed += tally.passed;
          total.checked += tally.checked;
          byVersion.set(version, total);
        }

        for (const [key, { up, down }] of hour.ratings) {
          const [named, version] = key.split(SEP) as [string, string];
          if (named === name) {
            const total = ratings.get(version) ?? { up: 0, down: 0 };
            total.up += up;
            total.down += down;
            ratings.set(version, total);
          }
        }
      }

      return {
        from: iso(window.from),
        to: iso(window.to),
        interval,
        prompt,
        series: listed.map((version) => ({
          version: version === "" ? null : version,
          points: [...series.get(version)!.entries()]
            .map(([at, acc]) => [Number(at), acc] as const)
            .sort(([a], [b]) => a - b)
            .map(([at, acc]) => promptPointOf(at, acc)),
        })),
        // As the API orders them: by the evaluator's name, then its id, then the version.
        evals: DEMO_EVALUATORS.filter((evaluator) => tallies.has(evaluator.id))
          .sort((a, b) => byText(a.name, b.name) || byText(a.id, b.id))
          .map((evaluator) => ({
            evaluatorId: evaluator.id,
            name: evaluator.name,
            kind: evaluator.kind,
            versions: [...tallies.get(evaluator.id)!.entries()]
              .sort(([a], [b]) => byText(a, b))
              .map(([version, tally]) => ({ version: version === "" ? null : version, ...tally })),
          })),
        ratings: listed.flatMap((version): PromptRating[] => {
          const total = ratings.get(version);
          return total === undefined ? [] : [{ version: version === "" ? null : version, ...total }];
        }),
      };
    },

    async modelSwap(projectId, query: ModelSwapQuery, signal): Promise<ModelSwap> {
      const now = begin(signal);
      checkProject(projectId);
      const window = windowOf(query, now, SWAP_LENGTH_MS);
      if (window.to - window.from > MAX_SWAP_MS) {
        invalid("from", "A simulation covers at most 31 days.");
      }

      const targetProvider = nonEmpty(query.targetProvider?.trim());
      const targetModel = nonEmpty(query.targetModel?.trim());
      if (targetProvider === undefined || targetModel === undefined) {
        invalid(targetProvider === undefined ? "targetProvider" : "targetModel", "Name the model to simulate: targetProvider and targetModel.");
      }

      const sourceProvider = nonEmpty(query.sourceProvider?.trim())?.toLowerCase();
      const sourceModel = nonEmpty(query.sourceModel?.trim());
      if ((sourceProvider === undefined) !== (sourceModel === undefined)) {
        invalid(
          sourceProvider === undefined ? "sourceProvider" : "sourceModel",
          "Give sourceProvider and sourceModel together, or neither for every model call.",
        );
      }

      const target =
        findPrice(targetProvider, targetModel) ??
        invalid("targetModel", "Pulse has no price for this model; GET /v1/prices lists the models it can price.");
      const source = sourceProvider === undefined || sourceModel === undefined ? null : { provider: sourceProvider, model: sourceModel };

      // Whole days that can no longer change come from their summaries; the edges are counted afresh.
      const tick = slicer(signal);
      const oldest = now - RETENTION_MS;
      const from = Math.max(window.from, oldest);
      const to = Math.min(window.to, now);
      const calls = emptySwapCalls();
      for (let cursor = from; cursor < to; ) {
        const dayStart = Math.floor(cursor / DAY_MS) * DAY_MS;
        const dayEnd = Math.min(dayStart + DAY_MS, to);
        const whole = cursor === dayStart && dayEnd === dayStart + DAY_MS;
        if (whole && dayEnd + 10 * MINUTE_MS <= now && dayStart - 5 * MINUTE_MS >= oldest) {
          mergeSwapCalls(calls, await swapDay(dayStart, now, tick));
        } else {
          await collectSwap(cursor, dayEnd, now, calls, tick);
        }

        cursor = dayEnd;
      }

      const swapped = (provider: string, model: string) =>
        source === null || (provider === source.provider && model === source.model);
      const usage = [...calls.usage.values()].filter((u) => swapped(u.provider, u.model));
      const of = (kind: "day" | "feature" | "user") => usage.filter((u) => u.kind === kind);
      const latency = [...calls.latency.entries()];
      return simulateSwap({
        from: iso(window.from),
        to: iso(window.to),
        target,
        source,
        days: of("day"),
        features: of("feature"),
        users: of("user"),
        latency: {
          recorded: latencyOf(latency.filter(([model, acc]) => swapped(acc.provider, model)).map(([, acc]) => acc)),
          target: latencyOf(
            latency
              .filter(([model, acc]) => findPrice(acc.provider, model) === target)
              .map(([, acc]) => acc),
          ),
        },
      });
    },

    async budget(projectId, signal): Promise<BudgetResponse> {
      const now = begin(signal);
      checkProject(projectId);
      // Spend per hour since the API's history start, within retention; hours that can no longer change come from their summaries.
      const tick = slicer(signal);
      const spend = new Map<number, number>();
      const oldest = Math.ceil((now - RETENTION_MS + 5 * MINUTE_MS) / HOUR_MS) * HOUR_MS;
      for (let start = Math.max(historyStart(now), oldest); start < now; start += HOUR_MS) {
        let bucket: Bucket | undefined;
        if (start + HOUR_MS + 10 * MINUTE_MS <= now) {
          bucket = await hourSummary(start, now, tick);
        } else {
          const into = new Map<number, Bucket>();
          await collect(start, Math.min(start + HOUR_MS, now), now, HOUR_MS, into, tick);
          bucket = into.get(start);
        }

        const cost = bucket?.get("")?.costUsd ?? 0;
        if (cost > 0) {
          spend.set(start, cost);
        }
      }

      return { budget: DEMO_BUDGET, status: evaluateBudget(now, spend, DEMO_BUDGET.dailyUsd, DEMO_BUDGET.monthlyUsd) };
    },
    saveBudget: async () => readOnly(),
    removeBudget: async () => readOnly(),

    async alerts(projectId, signal): Promise<AlertsResponse> {
      const now = begin(signal);
      checkProject(projectId);
      const tick = slicer(signal);
      const nowMinute = Math.floor(now / MINUTE_MS);
      // Windows that reach past retention would count calls that are gone, so evaluation starts where they are whole.
      const oldest = Math.ceil((now - RETENTION_MS) / MINUTE_MS) + LONGEST_WINDOW;
      const events: AlertEvent[] = [];
      for (const day of historyDays(now)) {
        const cached = alertDays.get(day);
        if (cached !== undefined) {
          events.push(...cached);
          continue;
        }

        const found: AlertEvent[] = [];
        for (const whole of incidentRanges(day)) {
          const range = { from: Math.max(whole.from, oldest), to: whole.to };
          if (range.from > nowMinute || range.from > range.to) {
            continue;
          }

          const calls = await minutes(range.from - LONGEST_WINDOW, Math.min(range.to, nowMinute), now, tick);
          found.push(...evaluateRange(range, windowValue(calls, range.from - LONGEST_WINDOW, Math.min(range.to, nowMinute)), now));
        }

        if (dayIsFinal(day, now)) {
          alertDays.set(day, found);
        }

        events.push(...found);
      }

      const valueAt = windowValue(await minutes(nowMinute - LONGEST_WINDOW + 1, nowMinute, now, tick), nowMinute - LONGEST_WINDOW + 1, nowMinute);
      return demoAlerts(events, (rule) => valueAt(rule.metric, nowMinute - rule.windowMinutes + 1, nowMinute), now);
    },
    createAlert: async () => readOnly(),
    updateAlert: async () => readOnly(),
    removeAlert: async () => readOnly(),
    rotateAlertSecret: async () => readOnly(),
    testAlert: async () => readOnly(),

    async evaluators(projectId, days, signal): Promise<EvaluatorsResponse> {
      const now = begin(signal);
      checkProject(projectId);
      const window = evalWindow(days, now);
      const { tallies, usage } = await evalTallies(window, now, slicer(signal));
      return { evaluators: [...DEMO_EVALUATORS], tallies, usage, days: window.days, maxEvaluators: 20 };
    },
    createEvaluator: async () => readOnly(),
    updateEvaluator: async () => readOnly(),
    removeEvaluator: async () => readOnly(),
    checkRecentEvaluator: async () => readOnly(),

    async previewEvaluator(projectId, input, signal): Promise<EvalPreview> {
      const now = begin(signal);
      checkProject(projectId);
      const check = previewCheck(input);
      const tick = slicer(signal);
      const from = now - RECENT_DAYS * DAY_MS;
      const found: { plan: TracePlan; index: number; startMs: number; spanId: string }[] = [];
      // Calls of a trace can start in the minute after it, so the scan goes a little past the last call it needs.
      let past = 0;
      for (let minute = Math.floor(now / MINUTE_MS); minute >= Math.floor(from / MINUTE_MS) - 3 && past <= 2; minute--) {
        await minuteTick(minute, tick);
        for (const plan of tracesInMinute(minute)) {
          if (!visible(plan, now)) {
            continue;
          }

          for (const [index, step] of plan.steps.entries()) {
            const startMs = plan.startMs + step.offsetMs;
            if (applies(input, step) && startMs >= from) {
              found.push({ plan, index, startMs, spanId: spanIdOf(plan, index) });
            }
          }
        }

        past += found.length >= PREVIEW_CALLS ? 1 : 0;
      }

      const calls: EvalPreviewCall[] = found
        .sort(newestCall)
        .slice(0, PREVIEW_CALLS)
        .map(({ plan, index, startMs, spanId }) => {
          const step = plan.steps[index]!;
          const reply = replyOf(plan, index);
          const outcome = reply === null ? { passed: null, reason: NO_REPLY } : check(reply);
          return { traceId: traceIdOf(plan), spanId, name: step.name, model: step.model, startedAt: iso(startMs), ...outcome };
        });
      return { calls };
    },

    async evalResults(projectId, evaluatorId, failedOnly, days, signal): Promise<EvalResults> {
      const now = begin(signal);
      checkProject(projectId);
      const evaluator = DEMO_EVALUATORS.find((candidate) => candidate.id === evaluatorId);
      if (evaluator === undefined) {
        notFound("evaluator");
      }

      const window = evalWindow(days, now);
      const tick = slicer(signal);
      // The tallies say how many there are to find, so a window without any is not scanned.
      const expected = (await evalTallies(window, now, tick)).tallies
        .filter((tally) => tally.evaluatorId === evaluatorId)
        .reduce((sum, tally) => sum + (failedOnly ? tally.checked - tally.passed : tally.checked), 0);
      const wanted = Math.min(100, expected);
      const found: { startMs: number; spanId: string; result: EvalResult }[] = [];
      const last = evaluator.enabled ? now : Math.min(now, Date.parse(evaluator.updatedAt) + 5 * MINUTE_MS);
      let past = 0;
      for (let minute = Math.floor(last / MINUTE_MS); wanted > 0 && minute >= Math.floor(window.from / MINUTE_MS) - 3 && past <= 2; minute--) {
        await minuteTick(minute, tick);
        for (const plan of tracesInMinute(minute)) {
          if (!visible(plan, now)) {
            continue;
          }

          for (const result of planResults(plan)) {
            if (result.evaluator.id !== evaluatorId || result.startMs < window.from || (failedOnly && result.passed)) {
              continue;
            }

            const step = plan.steps[result.index]!;
            const spanId = spanIdOf(plan, result.index);
            found.push({
              startMs: result.startMs,
              spanId,
              result: {
                traceId: traceIdOf(plan),
                spanId,
                spanName: step.name,
                model: step.model,
                startedAt: iso(result.startMs),
                passed: result.passed,
                reason: result.reason,
                evaluatedAt: iso(result.evaluatedAt),
              },
            });
          }
        }

        past += found.length >= wanted ? 1 : 0;
      }

      return { results: found.sort(newestCall).slice(0, 100).map((call) => call.result) };
    },

    async prices(signal): Promise<PriceList> {
      const now = begin(signal);
      return { at: iso(now), models: [...DEMO_PRICES] };
    },

    async providerKeys(projectId, signal): Promise<ProviderKeys> {
      begin(signal);
      checkProject(projectId);
      return DEMO_PROVIDER_KEYS;
    },
    setProviderKey: async () => readOnly(),
    removeProviderKey: async () => readOnly(),

    async replayPreview(projectId, traceId, spanId, _at, signal): Promise<ReplayPreview> {
      const { span, content } = recordedSpan(projectId, traceId, spanId, begin(signal));
      const { prompt, problem } = demoPrompt(content.input);
      return {
        provider: span.provider,
        model: span.model,
        maxTokens: 1_024,
        prompt,
        problem: problem ?? (demoOutputText(content.output) === null ? DEMO_NO_ANSWER : null),
      };
    },

    async replay(projectId, traceId, spanId, input: ReplayInput, _at, signal): Promise<ReplayResult> {
      const now = begin(signal);
      if (!(REPLAY_PROVIDERS as readonly string[]).includes(input.provider)) {
        invalid("provider", "Replay calls openai or anthropic.");
      }

      const badModel = modelProblem(input.model);
      if (badModel !== null) {
        invalid("model", badModel);
      }

      const maxTokens = input.maxTokens ?? 1_024;
      const badLimit = readMaxTokens(String(maxTokens)).problem;
      if (badLimit !== null) {
        invalid("maxTokens", badLimit);
      }

      const { span, content } = recordedSpan(projectId, traceId, spanId, now);
      const edited = input.messages !== undefined;
      let prompt: ReplayPrompt;
      if (edited) {
        const problem = promptProblem({ system: input.system ?? "", messages: input.messages ?? [] });
        if (problem !== null) {
          invalid("messages", problem);
        }

        prompt = { system: input.system?.trim() ? input.system : null, messages: input.messages ?? [] };
      } else {
        const reading = demoPrompt(content.input);
        if (reading.prompt === null) {
          throw new ApiError(422, "replay_unsupported", reading.problem ?? DEMO_NO_ANSWER, {}, "This span cannot be replayed.");
        }

        prompt = reading.prompt;
      }

      const output = demoOutputText(content.output);
      if (output === null) {
        throw new ApiError(422, "replay_unsupported", DEMO_NO_ANSWER, {}, "This span cannot be replayed.");
      }

      const original = {
        provider: span.provider,
        model: span.model,
        output,
        inputTokens: span.inputTokens,
        outputTokens: span.outputTokens,
        costUsd: span.costUsd,
        durationMs: span.durationMs,
        finishReason: null,
      };
      const replayed = simulateReplay({ recorded: original, prompt, edited, provider: input.provider, model: input.model, maxTokens, spanId });
      // The answer arrives after a pause, a fraction of the simulated latency, so the panel shows its wait.
      await wait(Math.min(1_200, 300 + replayed.durationMs / 4), signal);
      return { original, replay: replayed, prompt, edited, maxTokens };
    },

    // The demo has no model key: questions are read by the dashboard's rules.
    async askStatus(signal): Promise<AskStatus> {
      begin(signal);
      return { model: null };
    },
    ask: async () => {
      throw new ApiError(404, "ask_model_off", "No model reads questions in the demo.");
    },
  };
}
