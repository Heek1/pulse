import type {
  AlertRule,
  AlertRuleInput,
  AlertSecret,
  AlertsResponse,
  ApiKey,
  AskReading,
  AskStatus,
  AuditCheck,
  AuditPage,
  AuditQuery,
  BudgetInput,
  BudgetResponse,
  CreatedApiKey,
  DeadLetterPage,
  DeadLettersRetried,
  ErrorDetail,
  ErrorList,
  ErrorQuery,
  EvalChecked,
  EvalPreview,
  EvalResults,
  Evaluator,
  EvaluatorInput,
  RuleInput,
  EvaluatorsResponse,
  ExportQuery,
  FeedbackMetrics,
  Me,
  Member,
  MetricsQuery,
  ModelMetrics,
  ModelSwap,
  ModelSwapQuery,
  Organization,
  PriceList,
  PrivacyMetrics,
  PromptList,
  PromptQuery,
  PromptReport,
  PromptVersionsQuery,
  Project,
  ProviderKey,
  ProviderKeys,
  Providers,
  ReplayInput,
  ReplayPreview,
  ReplayResult,
  Role,
  SessionFilterQuery,
  SessionList,
  SessionQuery,
  SessionTotals,
  SessionTurns,
  SessionTurnsQuery,
  SpanContent,
  TraceDetail,
  TraceExport,
  TraceFilterQuery,
  TraceList,
  TraceQuery,
  TraceTotals,
  UserFilterQuery,
  UserList,
  UserQuery,
  UserTotals,
} from "./types";

/**
 * Everything the dashboard reads and changes. The running dashboard uses the
 * HTTP implementation (client.ts); the static demo build (Milestone 4) swaps in
 * one that answers from bundled data, so pages never call fetch themselves.
 */
export interface PulseApi {
  me(signal?: AbortSignal): Promise<Me>;
  providers(signal?: AbortSignal): Promise<Providers>;
  signOut(): Promise<void>;

  createOrganization(name: string): Promise<Organization>;
  renameOrganization(organizationId: string, name: string): Promise<Organization>;
  members(organizationId: string, signal?: AbortSignal): Promise<Member[]>;
  addMember(organizationId: string, login: string, role: Role): Promise<Member>;
  changeRole(organizationId: string, userId: string, role: Role): Promise<Member>;
  removeMember(organizationId: string, userId: string): Promise<void>;
  audit(organizationId: string, query: AuditQuery, signal?: AbortSignal): Promise<AuditPage>;
  verifyAudit(organizationId: string, signal?: AbortSignal): Promise<AuditCheck>;

  projects(organizationId: string, signal?: AbortSignal): Promise<Project[]>;
  createProject(organizationId: string, input: { name: string; slug?: string; retentionDays?: number }): Promise<Project>;
  project(projectId: string, signal?: AbortSignal): Promise<Project>;
  updateProject(projectId: string, input: { name?: string; retentionDays?: number }): Promise<Project>;
  /** Deletes the project and all of its data; `confirm` must be its slug (decision 0037). */
  deleteProject(projectId: string, confirm: string): Promise<void>;

  keys(projectId: string, signal?: AbortSignal): Promise<ApiKey[]>;
  createKey(projectId: string, name: string): Promise<CreatedApiKey>;
  revokeKey(projectId: string, keyId: string): Promise<void>;

  /** Batches Pulse accepted but could not store, newest first, without their content (decision 0041). */
  deadLetters(projectId: string, before?: string, signal?: AbortSignal): Promise<DeadLetterPage>;
  /** Sends one back to the ingest stream, or with no id every one there is, oldest first; `ingest_busy` when the stream is full. */
  retryDeadLetters(projectId: string, deadLetterId?: string): Promise<DeadLettersRetried>;
  /** Deletes one, or with no id all of them and the count of those not kept. */
  deleteDeadLetters(projectId: string, deadLetterId?: string): Promise<void>;

  traces(projectId: string, query: TraceQuery, signal?: AbortSignal): Promise<TraceList>;
  traceTotals(projectId: string, query: TraceFilterQuery, signal?: AbortSignal): Promise<TraceTotals>;
  /** The traces a filter matches as a JSON Lines file, oldest first; the API records the export in the audit log. */
  exportTraces(projectId: string, query: ExportQuery, signal?: AbortSignal): Promise<TraceExport>;
  trace(projectId: string, traceId: string, at?: string, signal?: AbortSignal): Promise<TraceDetail>;
  spanContent(projectId: string, traceId: string, spanId: string, at?: string, signal?: AbortSignal): Promise<SpanContent>;
  /** The sessions of a window: the traces that share a session ref, totalled (docs/decisions/0049). */
  sessions(projectId: string, query: SessionQuery, signal?: AbortSignal): Promise<SessionList>;
  sessionTotals(projectId: string, query: SessionFilterQuery, signal?: AbortSignal): Promise<SessionTotals>;
  /** One session as a conversation, 50 turns at a time. */
  sessionTurns(projectId: string, query: SessionTurnsQuery, signal?: AbortSignal): Promise<SessionTurns>;
  /** The people named on the traces of a window, the costliest first unless asked otherwise. */
  users(projectId: string, query: UserQuery, signal?: AbortSignal): Promise<UserList>;
  userTotals(projectId: string, query: UserFilterQuery, signal?: AbortSignal): Promise<UserTotals>;
  /** The different errors of a window, the most frequent first unless asked otherwise (docs/decisions/0055). */
  errors(projectId: string, query: ErrorQuery, signal?: AbortSignal): Promise<ErrorList>;
  /** One of them, with the latest times it happened. */
  error(projectId: string, errorId: string, query: MetricsQuery, signal?: AbortSignal): Promise<ErrorDetail>;
  modelMetrics(projectId: string, query: MetricsQuery, signal?: AbortSignal): Promise<ModelMetrics>;
  privacyMetrics(projectId: string, query: MetricsQuery, signal?: AbortSignal): Promise<PrivacyMetrics>;
  /** How people rated the answers: totals and a series by the hour or longer (docs/decisions/0051). */
  feedbackMetrics(projectId: string, query: MetricsQuery, signal?: AbortSignal): Promise<FeedbackMetrics>;
  /** The prompts the app's model calls used, each with its latest versions (docs/decisions/0048). */
  prompts(projectId: string, query: PromptQuery, signal?: AbortSignal): Promise<PromptList>;
  /** One prompt's versions side by side: a series each and each evaluator's verdicts. */
  promptVersions(projectId: string, query: PromptVersionsQuery, signal?: AbortSignal): Promise<PromptReport>;
  modelSwap(projectId: string, query: ModelSwapQuery, signal?: AbortSignal): Promise<ModelSwap>;

  budget(projectId: string, signal?: AbortSignal): Promise<BudgetResponse>;
  saveBudget(projectId: string, input: BudgetInput): Promise<BudgetResponse>;
  removeBudget(projectId: string): Promise<void>;

  alerts(projectId: string, signal?: AbortSignal): Promise<AlertsResponse>;
  createAlert(projectId: string, input: AlertRuleInput): Promise<AlertSecret>;
  updateAlert(projectId: string, ruleId: string, input: AlertRuleInput): Promise<AlertRule>;
  removeAlert(projectId: string, ruleId: string): Promise<void>;
  rotateAlertSecret(projectId: string, ruleId: string): Promise<AlertSecret>;
  /** Queues an alert.test delivery for the workers to send. */
  testAlert(projectId: string, ruleId: string): Promise<{ deliveryId: string }>;

  evaluators(projectId: string, days?: number, signal?: AbortSignal): Promise<EvaluatorsResponse>;
  createEvaluator(projectId: string, input: EvaluatorInput): Promise<Evaluator>;
  updateEvaluator(projectId: string, evaluatorId: string, input: EvaluatorInput): Promise<Evaluator>;
  /** Removes the evaluator and every result it wrote. */
  removeEvaluator(projectId: string, evaluatorId: string): Promise<void>;
  /** Checks a rule on the 20 most recent matching calls of the last 7 days; stores nothing. */
  /** Only a rule is previewed: a judge would spend the project's credits on every call. */
  previewEvaluator(projectId: string, input: RuleInput, signal?: AbortSignal): Promise<EvalPreview>;
  /** Checks up to 500 matching calls of the last 7 days and stores the results. */
  checkRecentEvaluator(projectId: string, evaluatorId: string): Promise<EvalChecked>;
  /** The evaluator's 100 most recent results, newest first. */
  evalResults(projectId: string, evaluatorId: string, failedOnly: boolean, days?: number, signal?: AbortSignal): Promise<EvalResults>;

  /** The project's provider keys for Replay: which exist, never the keys themselves. */
  providerKeys(projectId: string, signal?: AbortSignal): Promise<ProviderKeys>;
  setProviderKey(projectId: string, provider: string, key: string): Promise<ProviderKey>;
  removeProviderKey(projectId: string, provider: string): Promise<void>;
  /** The prompt a replay of the span would send, or why it cannot be replayed. */
  replayPreview(projectId: string, traceId: string, spanId: string, at?: string, signal?: AbortSignal): Promise<ReplayPreview>;
  /** Re-runs the span's call with the project's own key; the API records it in the audit log first. */
  replay(projectId: string, traceId: string, spanId: string, input: ReplayInput, at?: string, signal?: AbortSignal): Promise<ReplayResult>;

  prices(signal?: AbortSignal): Promise<PriceList>;

  /** Whether a model reads Ask Pulse questions on this instance. */
  askStatus(signal?: AbortSignal): Promise<AskStatus>;
  /** Has the model read a question into a query; sends the question only, never trace content. */
  ask(projectId: string, question: string, signal?: AbortSignal): Promise<AskReading>;
}
