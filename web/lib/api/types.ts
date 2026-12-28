/**
 * Shapes of the dashboard API (docs/api/dashboard.md). Ids are strings; times
 * are RFC 3339 strings; money is a JSON number of US dollars.
 */

export type Role = "owner" | "member";
export type RetentionDays = 1 | 7 | 30 | 90;
export const RETENTION_DAYS: readonly RetentionDays[] = [1, 7, 30, 90];

export interface MeUser {
  id: string;
  login: string;
  name: string | null;
  avatarUrl: string | null;
}

export interface MeProject {
  id: string;
  name: string;
  slug: string;
  retentionDays: number;
}

export interface MeOrganization {
  id: string;
  name: string;
  role: Role;
  projects: MeProject[];
}

export interface Me {
  user: MeUser;
  organizations: MeOrganization[];
}

export interface Providers {
  github: boolean;
}

export interface Organization {
  id: string;
  name: string;
  role: Role;
  createdAt: string;
}

export interface Member {
  userId: string;
  login: string;
  name: string | null;
  avatarUrl: string | null;
  role: Role;
  joinedAt: string;
}

export interface Project {
  id: string;
  organizationId: string;
  name: string;
  slug: string;
  retentionDays: number;
  createdAt: string;
}

export interface ApiKey {
  id: string;
  name: string;
  prefix: string;
  createdAt: string;
  lastUsedAt: string | null;
  revokedAt: string | null;
}

/** Who made an audited change, with the login they had then. */
export interface AuditActor {
  id: string;
  login: string | null;
}

/** One administrative change, in the organisation's hash chain (docs/decisions/0024). */
export interface AuditEntry {
  seq: number;
  at: string;
  /** Null for the command line. */
  actor: AuditActor | null;
  action: string;
  projectId: string | null;
  /** The key or user the change was about. */
  subject: string | null;
  /** Names, roles, key prefixes and retention as strings; null if unreadable. */
  details: Record<string, string> | null;
  hash: string;
}

/** Entries newest first; `nextBefore` reads the next, older page. */
export interface AuditPage {
  items: AuditEntry[];
  nextBefore: number | null;
}

export interface AuditQuery {
  before?: number;
  limit?: number;
}

/** The recorded end of a chain. */
export interface AuditHead {
  seq: number;
  hash: string;
}

export type AuditBreakReason = "changed" | "unlinked" | "missing" | "head";

/** A whole chain recomputed: intact, or its first broken link. */
export interface AuditCheck {
  intact: boolean;
  /** Entries found intact before the first broken link. */
  entries: number;
  head: AuditHead | null;
  broken: { seq: number; reason: AuditBreakReason; entry: AuditEntry | null } | null;
  checkedAt: string;
}

/** The only response that ever holds a full key. */
export interface CreatedApiKey {
  id: string;
  name: string;
  prefix: string;
  key: string;
}

export type SpanStatus = "ok" | "error";
export type SpanKind = "llm" | "tool" | "retrieval" | "chain" | "agent";

export interface Trace {
  traceId: string;
  name: string | null;
  startedAt: string;
  endedAt: string | null;
  durationMs: number | null;
  status: SpanStatus;
  userRef: string | null;
  sessionRef: string | null;
  tags: string[];
  spanCount: number;
  errorCount: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  models: string[];
  /** What a person thought of the answer, or null when nobody rated it (docs/decisions/0051). */
  feedback: Feedback | null;
}

/** A thumbs up or a thumbs down. */
export type Rating = "up" | "down";

export interface Feedback {
  rating: Rating;
  /** What they wrote with it, or null. */
  comment: string | null;
  ratedAt: string;
}

/** Which rated traces to list: by rating, any rated ones, or those rated with a comment. */
export type FeedbackFilter = Rating | "any" | "comment";

export interface TraceList {
  items: Trace[];
  nextCursor: string | null;
}

/** The order of a trace list: only `newest` has further pages. */
export type TraceSort = "newest" | "slowest" | "costliest";

/** Which traces to read; the same filters total them. */
export interface TraceFilterQuery {
  from?: string;
  to?: string;
  status?: SpanStatus;
  provider?: string;
  model?: string;
  /** Traces with a model call made with this prompt, exactly (docs/decisions/0048). */
  prompt?: string;
  /** With `prompt`: only calls made with this version of it. */
  promptVersion?: string;
  tags?: string[];
  user?: string;
  session?: string;
  name?: string;
  minDurationMs?: number;
  minCostUsd?: number;
  feedback?: FeedbackFilter;
}

export interface TraceQuery extends TraceFilterQuery {
  sort?: TraceSort;
  limit?: number;
  cursor?: string;
}

/** Which traces to export: the list's filters, and whether to include prompts and outputs. */
export interface ExportQuery extends TraceFilterQuery {
  content: boolean;
}

/** A file of traces from the export (docs/api/dashboard.md, "Export"), as JSON Lines. */
export interface TraceExport {
  file: Blob;
  fileName: string;
  /** Traces in the file. */
  traces: number;
  /** False when the file stopped at the export's limit and ends with a cursor line. */
  complete: boolean;
}

/** Totals over the traces a filter matches; percentiles are of trace durations. */
export interface TraceTotals {
  from: string;
  to: string;
  traces: number;
  errorTraces: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  p50Ms: number | null;
  p95Ms: number | null;
}

/** The traces that share a session ref, totalled over the window asked for (docs/decisions/0049). */
export interface Session {
  sessionRef: string;
  /** The user of its latest trace that names one. */
  userRef: string | null;
  startedAt: string;
  /** When its last trace ended. */
  endedAt: string;
  durationMs: number;
  traces: number;
  errorTraces: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  /** Its traces that a person rated up, and down. */
  ratedUp: number;
  ratedDown: number;
}

export interface SessionList {
  items: Session[];
  nextCursor: string | null;
}

/** The order of a session list: only `recent` (latest activity first) has further pages. */
export type SessionSort = "recent" | "busiest" | "costliest";

/** Which sessions to read; the same filters total them. */
export interface SessionFilterQuery {
  from?: string;
  to?: string;
  /** `error` for sessions with a failed trace, `ok` for those without one. */
  status?: SpanStatus;
  user?: string;
}

export interface SessionQuery extends SessionFilterQuery {
  sort?: SessionSort;
  limit?: number;
  cursor?: string;
}

/** Totals over the sessions a filter matches. */
export interface SessionTotals {
  from: string;
  to: string;
  sessions: number;
  errorSessions: number;
  traces: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
}

/** One trace of a session, with what was asked and answered in it, up to 2,000 characters each. */
export interface SessionTurn {
  trace: Trace;
  /** Null when no content was captured, it was cut short, or it holds no plain text. */
  asked: string | null;
  answered: string | null;
}

/** A session as a conversation: its totals and a page of its traces, oldest first. */
export interface SessionTurns {
  session: Session;
  turns: SessionTurn[];
  nextCursor: string | null;
}

export interface SessionTurnsQuery {
  session: string;
  /** Without a window it covers the last 92 days, so the conversation is whole. */
  from?: string;
  to?: string;
  cursor?: string;
}

/** A person the app names on its traces: what those that started in the window asked for add up to. */
export interface User {
  userRef: string;
  /** When the first of these traces started, and the last one ended. */
  firstSeenAt: string;
  lastSeenAt: string;
  /** How many sessions these traces name. */
  sessions: number;
  traces: number;
  errorTraces: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  /** How many of these traces' answers the person rated helpful, and not helpful. */
  ratedUp: number;
  ratedDown: number;
}

export interface UserList {
  items: User[];
  nextCursor: string | null;
}

/** Only `recent` has further pages; the others are the top of the window. */
export type UserSort = "costliest" | "busiest" | "failing" | "recent";

/** Which users to read; the same filters total them. */
export interface UserFilterQuery {
  from?: string;
  to?: string;
  /** `error` for users with a failed trace, `ok` for those without one. */
  status?: SpanStatus;
  user?: string;
}

export interface UserQuery extends UserFilterQuery {
  sort?: UserSort;
  limit?: number;
  cursor?: string;
}

/** Totals over the users a filter matches. */
export interface UserTotals {
  from: string;
  to: string;
  users: number;
  errorUsers: number;
  traces: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  /** A tenth of the users, rounded up, and what the costliest that many cost together. */
  topUsers: number;
  topCostUsd: number;
  /** The window's traces that name no user, whatever the filters. */
  unnamedTraces: number;
}

/** The orders of the error list; each is the top of its window. */
export type ErrorSort = "frequent" | "newest" | "recent";

export interface ErrorQuery extends MetricsQuery {
  kind?: SpanKind;
  model?: string;
  sort?: ErrorSort;
  limit?: number;
}

/** Failures that are the same: one step failing with one message (docs/decisions/0055). */
export interface ErrorGroup {
  id: string;
  kind: SpanKind;
  name: string;
  /** The latest message, with the ids and amounts it had. */
  message: string | null;
  errors: number;
  traces: number;
  /** The different users whose traces failed this way. */
  users: number;
  /** The first time still stored, which can be before the window. */
  firstSeenAt: string;
  lastSeenAt: string;
  /** Whether it was first seen in the window; null when the project keeps nothing older to tell. */
  isNew: boolean | null;
  models: string[];
  /** How often it happened in each of 24 equal parts of the window. */
  trend: number[];
  latest: { traceId: string; spanId: string; startedAt: string };
}

export interface ErrorTotals {
  errors: number;
  groups: number;
  newGroups: number | null;
  traces: number;
  users: number;
}

export interface ErrorPoint {
  at: string;
  errors: number;
}

export interface ErrorList {
  from: string;
  to: string;
  interval: MetricsInterval;
  totals: ErrorTotals;
  /** Only the steps with errors. */
  series: ErrorPoint[];
  items: ErrorGroup[];
}

/** One time an error happened. */
export interface ErrorOccurrence {
  traceId: string;
  spanId: string;
  startedAt: string;
  message: string | null;
  model: string | null;
  traceName: string | null;
  userRef: string | null;
}

export interface ErrorDetail {
  from: string;
  to: string;
  interval: MetricsInterval;
  error: ErrorGroup;
  series: ErrorPoint[];
  /** The 50 latest in the window. */
  occurrences: ErrorOccurrence[];
}

export interface Span {
  spanId: string;
  parentSpanId: string | null;
  depth: number;
  kind: SpanKind;
  name: string;
  startedAt: string;
  endedAt: string;
  durationMs: number;
  status: SpanStatus;
  errorMessage: string | null;
  provider: string | null;
  model: string | null;
  inputTokens: number | null;
  outputTokens: number | null;
  costUsd: number | null;
  /**
   * The parts of `inputTokens` read from and written to the provider's prompt
   * cache, and what the cache saved against the plain input price (negative when
   * it wrote more than it read); null for a call that did not use the cache
   * (docs/decisions/0042).
   */
  cacheReadTokens?: number | null;
  cacheWriteTokens?: number | null;
  cacheSavedUsd?: number | null;
  /** How long a streamed call took to its first token; null when it did not stream (docs/decisions/0054). */
  firstTokenMs?: number | null;
  /** What Budget Guard did to this call, as the SDK recorded it; null when it did nothing. */
  guard: SpanGuard | null;
  /** The prompt the call was made with (docs/decisions/0048); absent from APIs older than it. */
  prompt?: SpanPrompt | null;
  /** The error a failed step is one of; null when a step inside it failed first (docs/decisions/0055). */
  errorId?: string | null;
}

/** A prompt template and its version, as the app named them; `version` is null when the app gave none. */
export interface SpanPrompt {
  name: string;
  version: string | null;
}

export type GuardAction = "warn" | "downgrade" | "block";

/** The SDK's `pulse.guard.*` attributes of a span (docs/decisions/0026). */
export interface SpanGuard {
  action: GuardAction;
  /** "unreachable": Pulse could not be reached and the app fails closed. */
  reason: "exceeded" | "unreachable" | null;
  /** The budget that was used up. */
  period: "day" | "month" | null;
  /** For a downgrade, the model the app asked for; the span's model is the one called. */
  requestedModel: string | null;
}

export interface TraceDetail {
  trace: Trace;
  metadata: unknown;
  spans: Span[];
  truncated: boolean;
  /** The evaluators' results on the trace's model calls, by span start (docs/decisions/0044). */
  evals: SpanEval[];
}

/** One evaluator's pass or fail on one span, under the evaluator's current name. */
export interface SpanEval {
  spanId: string;
  evaluatorId: string;
  name: string;
  passed: boolean;
  reason: string;
  evaluatedAt: string;
}

export interface SpanContent {
  spanId: string;
  input: unknown;
  output: unknown;
  attributes: unknown;
}

export type MetricsInterval = "1m" | "5m" | "15m" | "1h" | "6h" | "1d";

export interface CallStats {
  calls: number;
  errors: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  /** What the prompt cache read, wrote and saved, added up; 0 without cached calls. */
  cacheReadTokens?: number;
  cacheWriteTokens?: number;
  cacheSavedUsd?: number;
  avgMs: number | null;
  p50Ms: number | null;
  p95Ms: number | null;
  /** The calls that streamed, and how long they took to their first token; absent from APIs older than decision 0054. */
  streamedCalls?: number;
  firstTokenP50Ms?: number | null;
  firstTokenP95Ms?: number | null;
}

export interface MetricsPoint {
  at: string;
  stats: CallStats;
}

export interface ModelSeries {
  provider: string;
  model: string;
  totals: CallStats;
  series: MetricsPoint[];
}

export interface ModelMetrics {
  from: string;
  to: string;
  interval: MetricsInterval;
  totals: CallStats;
  series: MetricsPoint[];
  models: ModelSeries[];
}

export interface MetricsQuery {
  from?: string;
  to?: string;
  interval?: MetricsInterval;
}

/** One kind of value the SDK's Privacy Shield masked, such as "email", a custom pattern's name or "redact_failed". */
export interface PrivacyKind {
  kind: string;
  /** Values of this kind the SDK replaced. */
  masked: number;
  /** Spans in which it replaced at least one. */
  spans: number;
}

export interface PrivacyPoint {
  at: string;
  /** Everything masked in the bucket. */
  masked: number;
  /** The most masked kinds (up to 8), one by one. */
  kinds: Record<string, number>;
}

export interface PrivacySpanName {
  name: string;
  masked: number;
  kinds: Record<string, number>;
}

/** What the SDK masked before sending, as counts: never a value (docs/decisions/0025). */
export interface PrivacyMetrics {
  from: string;
  to: string;
  interval: MetricsInterval;
  masked: number;
  kinds: PrivacyKind[];
  series: PrivacyPoint[];
  spanNames: PrivacySpanName[];
}

/** Ratings of the traces that started in one bucket. */
export interface FeedbackPoint {
  at: string;
  up: number;
  down: number;
}

/** How people rated the answers of a window, by when each was given; only buckets with ratings are listed. */
export interface FeedbackMetrics {
  from: string;
  to: string;
  interval: MetricsInterval;
  up: number;
  down: number;
  /** Ratings that came with a comment. */
  comments: number;
  series: FeedbackPoint[];
}

/** Which prompts to list: a window, 7 days before `to` by default. */
export interface PromptQuery {
  from?: string;
  to?: string;
}

/** Which prompt's versions to compare; the step is one hour or longer. */
export interface PromptVersionsQuery extends PromptQuery {
  name: string;
  interval?: "1h" | "6h" | "1d";
}

/**
 * Model calls made with one version of a prompt over a window. `costPerCallUsd`
 * divides the cost by the priced calls only; it is null when none was priced.
 */
export interface PromptVersion {
  /** Null for the calls made without a version. */
  version: string | null;
  calls: number;
  pricedCalls: number;
  errors: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  costPerCallUsd: number | null;
  avgMs: number | null;
  p50Ms: number | null;
  p95Ms: number | null;
  models: string[];
  /** The UTC hours of its first and last call in the window. */
  firstSeen: string;
  lastSeen: string;
}

/** One prompt over a window: totals over every version, and its 20 most recently used versions, the latest first. */
export interface PromptSummary {
  name: string;
  calls: number;
  errors: number;
  costUsd: number;
  versionCount: number;
  versions: PromptVersion[];
}

/** The prompts of a window, the most used first (at most 50). */
export interface PromptList {
  from: string;
  to: string;
  prompts: PromptSummary[];
}

/** One bucket of a version's series. */
export interface PromptPoint {
  at: string;
  calls: number;
  errors: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  costPerCallUsd: number | null;
  avgMs: number | null;
  p50Ms: number | null;
  p95Ms: number | null;
}

/** A version's buckets that had calls. */
export interface PromptSeries {
  version: string | null;
  points: PromptPoint[];
}

/** One evaluator's passes and checks on the calls of each version it checked. */
export interface PromptEval {
  evaluatorId: string;
  name: string;
  kind: EvalKind;
  versions: { version: string | null; passed: number; checked: number }[];
}

/** One prompt's versions side by side (docs/api/dashboard.md, "Prompt versions"). */
export interface PromptReport {
  from: string;
  to: string;
  interval: MetricsInterval;
  prompt: PromptSummary;
  series: PromptSeries[];
  evals: PromptEval[];
  /** How people rated the traces that called each version; a version nobody rated is left out. */
  ratings: PromptRating[];
}

export interface PromptRating {
  version: string | null;
  up: number;
  down: number;
}

/** A model's price, in USD per million tokens. */
export interface ModelPrice {
  provider: string;
  model: string;
  inputPerMTok: number;
  outputPerMTok: number;
  /**
   * Input read from the prompt cache, written to it at the provider's default
   * lifetime, and at the longer one. Null: the input price applies (for a long
   * write, the write price).
   */
  cacheReadPerMTok?: number | null;
  cacheWritePerMTok?: number | null;
  cacheWriteLongPerMTok?: number | null;
}

/** Who reads Ask Pulse questions (docs/decisions/0029): a model, or null for the dashboard's own rules. */
export interface AskStatus {
  model: string | null;
}

/**
 * The query a model read from a question, checked by the API's allow-list.
 * Fields the question did not set are null. The dashboard checks it again.
 */
export interface AskReading {
  query: Record<string, unknown>;
  /** The part of the question no field could express. */
  unsupported: string | null;
  model: string;
}

export interface PriceList {
  at: string;
  models: ModelPrice[];
}

/** Calls compared by the simulation: only those with a recorded cost. */
export interface SwapTotals {
  calls: number;
  inputTokens: number;
  outputTokens: number;
  recordedCostUsd: number;
  simulatedCostUsd: number;
}

export interface SwapDay extends SwapTotals {
  /** A UTC day, yyyy-mm-dd. */
  day: string;
}

export interface SwapFeature extends SwapTotals {
  /** The trace name; null for unnamed traces. */
  name: string | null;
}

export interface SwapUser extends SwapTotals {
  userRef: string;
}

/** Input tokens of the compared calls read from and written to the prompt cache. */
export interface SwapCacheTokens {
  cacheReadTokens?: number;
  cacheWriteTokens?: number;
}

export interface SwapModel extends SwapTotals, SwapCacheTokens {
  provider: string;
  model: string;
  /** Calls to this model without a known price, left out of both costs. */
  unpricedCalls: number;
}

export interface LatencyEstimate {
  calls: number;
  p50Ms: number | null;
  p95Ms: number | null;
}

/** The window's model calls next to the same calls on the target model (docs/decisions/0022). */
export interface ModelSwap {
  from: string;
  to: string;
  target: ModelPrice;
  source: { provider: string; model: string } | null;
  totals: SwapTotals & SwapCacheTokens;
  unpricedCalls: number;
  latency: { recorded: LatencyEstimate; target: LatencyEstimate };
  days: SwapDay[];
  features: SwapFeature[];
  users: SwapUser[];
  models: SwapModel[];
}

export interface ModelSwapQuery {
  targetProvider: string;
  targetModel: string;
  /** Swap only this model's calls; both or neither. */
  sourceProvider?: string;
  sourceModel?: string;
  from?: string;
  to?: string;
}

// --- Budget Guard (docs/decisions/0026) -------------------------------------------------

/** What the SDK does once a period's spend reaches its limit. */
export type BudgetPolicy = "warn" | "downgrade" | "block";
export const BUDGET_POLICIES: readonly BudgetPolicy[] = ["warn", "downgrade", "block"];

/** How a period stands against its limit: always "ok" without one. */
export type BudgetState = "ok" | "nearing" | "exceeded";

export type BudgetPeriod = "day" | "month";

/** A model and the cheaper one of the same provider the SDK calls instead. */
export interface ModelDowngrade {
  provider: string;
  from: string;
  to: string;
}

export interface Budget {
  /** Limits in US dollars; at least one is set. */
  monthlyUsd: number | null;
  dailyUsd: number | null;
  policy: BudgetPolicy;
  /** Kept whatever the policy; the SDK receives them only with "downgrade". */
  downgrades: ModelDowngrade[];
  updatedAt: string;
}

/** What had been spent since the start of the period by `at`. */
export interface SpendPoint {
  at: string;
  spentUsd: number;
}

/** What will have been spent by `at`: the 10th percentile, the expectation and the 90th. */
export interface ConePoint {
  at: string;
  lowUsd: number;
  midUsd: number;
  highUsd: number;
}

/** A UTC day or month: spend so far, the limit and where the period is heading. */
export interface BudgetPeriodStatus {
  start: string;
  end: string;
  spentUsd: number;
  limitUsd: number | null;
  state: BudgetState;
  /** Where the period is expected to end, and the 10th to 90th percentile of it. */
  lowUsd: number;
  midUsd: number;
  highUsd: number;
  /** Spend so far at every hour (day) or midnight (month) from the start, then now. */
  actual: SpendPoint[];
  /** From now to the end of the period, at the same steps. */
  cone: ConePoint[];
}

export interface BudgetStatus {
  evaluatedAt: string;
  /** The worse of the two periods. */
  state: BudgetState;
  /** The period that set the state; null when both are "ok". */
  period: BudgetPeriod | null;
  day: BudgetPeriodStatus;
  month: BudgetPeriodStatus;
}

/** The budget (null without one) and where spend stands either way. */
export interface BudgetResponse {
  budget: Budget | null;
  status: BudgetStatus;
}

export interface BudgetInput {
  monthlyUsd: number | null;
  dailyUsd: number | null;
  policy: BudgetPolicy;
  downgrades: ModelDowngrade[];
}

// --- Alerts (docs/decisions/0028) ------------------------------------------------------

export type AlertMetric = "error_rate" | "cost" | "p95_latency" | "calls";
export const ALERT_METRICS: readonly AlertMetric[] = ["error_rate", "p95_latency", "cost", "calls"];

export type AlertComparison = "above" | "below";

export type AlertState = "ok" | "firing";

/** A rule that watches a project's model calls and calls a webhook when its condition starts and stops holding. */
export interface AlertRule {
  id: string;
  name: string;
  metric: AlertMetric;
  comparison: AlertComparison;
  threshold: number;
  windowMinutes: number;
  /** The full URL for owners; null for members, because its path can hold a token. */
  webhookUrl: string | null;
  webhookHost: string;
  enabled: boolean;
  state: AlertState;
  stateSince: string;
  /** What the last evaluation saw; null with too few calls for a rate or a percentile, or before the first one. */
  lastValue: number | null;
  evaluatedAt: string | null;
  createdAt: string;
  updatedAt: string;
}

/** A time a rule fired, and when it resolved (null while it still fires). */
export interface AlertEvent {
  id: string;
  ruleId: string;
  firedAt: string;
  firedValue: number;
  resolvedAt: string | null;
  /** Null when the rule was turned off or changed while firing, or had too little data to say. */
  resolvedValue: number | null;
}

export type AlertDeliveryKind = "firing" | "resolved" | "test";
export type AlertDeliveryStatus = "pending" | "delivered" | "failed";

/** One webhook request and its attempts so far. */
export interface AlertDelivery {
  id: string;
  ruleId: string;
  eventId: string | null;
  kind: AlertDeliveryKind;
  status: AlertDeliveryStatus;
  attempts: number;
  createdAt: string;
  lastAttemptAt: string | null;
  nextAttemptAt: string | null;
  lastStatusCode: number | null;
  /** invalid_url, blocked_address, dns, connect, tls, timeout, redirect, http_status or secret. */
  lastError: string | null;
}

export interface AlertsResponse {
  rules: AlertRule[];
  /** The last 30 days, and any still firing. */
  events: AlertEvent[];
  /** The latest 100. */
  deliveries: AlertDelivery[];
  maxRules: number;
}

export interface AlertRuleInput {
  name: string;
  metric: AlertMetric;
  comparison: AlertComparison;
  threshold: number;
  windowMinutes: number;
  webhookUrl: string;
  enabled: boolean;
}

/** A rule with its signing secret, which only this answer shows. */
export interface AlertSecret {
  rule: AlertRule;
  secret: string;
}

/** A project's key for one LLM provider, as the API shows it: never the key itself (docs/decisions/0035). */
export interface ProviderKey {
  provider: string;
  /** The key's last four characters, to tell keys apart. */
  hint: string;
  updatedAt: string;
}

export interface ProviderKeys {
  /** The providers Replay can call. */
  providers: string[];
  keys: ProviderKey[];
}

/**
 * A batch Pulse accepted but could not store, without its content
 * (docs/decisions/0041): after three tries, or at once when it could not be read.
 */
export interface DeadLetter {
  id: string;
  failedAt: string;
  /** When the API accepted it; null when the workers could not read it. */
  receivedAt: string | null;
  /** When Pulse deletes it: the project's retention from receipt, at most 7 days. */
  expiresAt: string;
  /** The error's type and message, never a stack trace. */
  error: string;
  /** Tries before Pulse gave up; 0 for a batch it could not read. */
  failures: number;
  spans: number;
  traces: number;
  /** Up to five distinct span names, to recognise the batch. */
  spanNames: string[];
}

/** One page of a project's failed batches, newest first. */
export interface DeadLetterPage {
  items: DeadLetter[];
  /** Pass as `before` for the next page; null on the last. */
  next: string | null;
  total: number;
  /** Batches that failed after `limit` were kept, only counted. */
  notKept: number;
  lastNotKeptAt: string | null;
  limit: number;
}

export interface DeadLettersRetried {
  retried: number;
  remaining: number;
}

// --- Evals (docs/decisions/0044) ---------------------------------------------------------

export type EvalRule = "contains" | "not_contains" | "matches" | "json" | "max_length";
export const EVAL_RULES: readonly EvalRule[] = ["contains", "not_contains", "matches", "json", "max_length"];

/** A rule Pulse checks itself, or a judge: a model that grades a sample of calls against a criterion. */
export type EvalKind = "rule" | "judge";

/** A check a project runs on the replies of its model calls. */
export interface Evaluator {
  id: string;
  name: string;
  kind: EvalKind;
  /** A rule's check; null for a judge. */
  rule: EvalRule | null;
  /** The text, pattern or length the rule checks against; null for json and for a judge. */
  value: string | null;
  /** Only calls with this span name, or every model call when null. */
  spanName: string | null;
  /** Only calls to this model, or every model when null. */
  model: string | null;
  enabled: boolean;
  createdAt: string;
  updatedAt: string;
  /** What a good reply does, in plain words; a judge's settings are null for a rule. */
  criterion: string | null;
  /** The provider and model that grade, with the project's own key. */
  judgeProvider: string | null;
  judgeModel: string | null;
  /** The share of matching new calls the judge grades, 1 to 100. */
  samplePercent: number | null;
  /** The most calls the judge grades in a UTC day. */
  dailyLimit: number | null;
  /** Why the judge last left a call ungraded, such as "key_rejected"; its next verdict clears it. */
  lastError: string | null;
  lastErrorAt: string | null;
}

/** Passes and checks of one evaluator on one UTC day for one model. */
export interface EvalTally {
  evaluatorId: string;
  /** yyyy-mm-dd, UTC. */
  day: string;
  model: string | null;
  passed: number;
  checked: number;
}

/** What one judge spent on one UTC day: its grading calls are billed to the project's key. */
export interface JudgeUsage {
  evaluatorId: string;
  /** yyyy-mm-dd, UTC. */
  day: string;
  calls: number;
  inputTokens: number;
  outputTokens: number;
  costUsd: number;
  /** Calls to a model Pulse has no price for, so not in the cost. */
  unpriced: number;
}

export interface EvaluatorsResponse {
  evaluators: Evaluator[];
  tallies: EvalTally[];
  usage: JudgeUsage[];
  /** The days the tallies and the usage cover, today included. */
  days: number;
  maxEvaluators: number;
}

interface EvaluatorScope {
  name: string;
  spanName: string | null;
  model: string | null;
  enabled: boolean;
}

export interface RuleInput extends EvaluatorScope {
  kind: "rule";
  rule: EvalRule;
  value: string | null;
}

export interface JudgeInput extends EvaluatorScope {
  kind: "judge";
  criterion: string;
  judgeProvider: string;
  judgeModel: string;
  samplePercent: number;
  dailyLimit: number;
}

/** An evaluator's settings as the API takes them; a saved evaluator keeps its kind. */
export type EvaluatorInput = RuleInput | JudgeInput;

/** A recent call as a preview checked it; `passed` is null when it was stored without its reply. */
export interface EvalPreviewCall {
  traceId: string;
  spanId: string;
  name: string;
  model: string | null;
  startedAt: string;
  passed: boolean | null;
  reason: string;
}

export interface EvalPreview {
  calls: EvalPreviewCall[];
}

/** What a recent check stored. */
export interface EvalChecked {
  checked: number;
  passed: number;
  /** Calls stored without their reply, so not checked. */
  skipped: number;
}

export interface EvalResult {
  traceId: string;
  spanId: string;
  spanName: string;
  model: string | null;
  startedAt: string;
  passed: boolean;
  reason: string;
  evaluatedAt: string;
}

export interface EvalResults {
  results: EvalResult[];
}

export type ReplayRole = "user" | "assistant";

export interface ReplayTurn {
  role: ReplayRole;
  text: string;
}

/** A prompt Replay can send: system instructions and text turns. */
export interface ReplayPrompt {
  system: string | null;
  messages: ReplayTurn[];
}

/** What a replay of a span would send, or why its recorded prompt cannot be replayed. */
export interface ReplayPreview {
  provider: string | null;
  model: string | null;
  /** The recorded token limit, or 1,024, held to 8,192. */
  maxTokens: number;
  prompt: ReplayPrompt | null;
  /** Why the recorded prompt cannot be replayed as it is; null when it can. */
  problem: string | null;
}

export interface ReplayInput {
  provider: string;
  model: string;
  maxTokens?: number;
  /** With `messages`, sent instead of the recorded prompt. */
  system?: string | null;
  messages?: ReplayTurn[];
}

/** One side of a replay: the recorded call or the new one. */
export interface ReplaySide {
  provider: string | null;
  model: string | null;
  output: string | null;
  inputTokens: number | null;
  outputTokens: number | null;
  costUsd: number | null;
  durationMs: number;
  finishReason: string | null;
}

export interface ReplayResult {
  original: ReplaySide;
  replay: ReplaySide;
  /** The prompt that was sent. */
  prompt: ReplayPrompt;
  edited: boolean;
  maxTokens: number;
}
