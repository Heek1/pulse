import type { PulseApi } from "./source";
import type {
  AuditQuery,
  ErrorQuery,
  ExportQuery,
  MetricsQuery,
  ModelSwapQuery,
  PromptQuery,
  PromptVersionsQuery,
  SessionFilterQuery,
  SessionQuery,
  SessionTurnsQuery,
  TraceExport,
  TraceFilterQuery,
  TraceQuery,
  UserFilterQuery,
  UserQuery,
} from "./types";

/** A failed API call, from the API's problem document (docs/api/dashboard.md, "Errors"). */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
    message: string,
    readonly fields: Readonly<Record<string, readonly string[]>> = {},
    /** The problem's short summary, when it has one beside the message. */
    readonly title?: string,
  ) {
    super(message);
    this.name = "ApiError";
  }

  /** The first message about one request field, if the API named it. */
  field(name: string): string | undefined {
    return this.fields[name]?.[0];
  }
}

/** The error's message for people: the API's own wording, or a plain fallback. */
export function errorMessage(error: unknown): string {
  if (error instanceof ApiError) {
    return error.message;
  }

  return "Pulse could not be reached. Check your connection and try again.";
}

type Query = Record<string, string | number | readonly string[] | undefined>;

/** A query string from defined, non-empty values; arrays repeat the name. */
export function queryString(query: Query): string {
  const params = new URLSearchParams();
  for (const [name, value] of Object.entries(query)) {
    if (value === undefined || value === "") {
      continue;
    }

    if (Array.isArray(value)) {
      for (const item of value) {
        if (item !== "") {
          params.append(name, item);
        }
      }
    } else {
      params.append(name, String(value));
    }
  }

  const text = params.toString();
  return text === "" ? "" : `?${text}`;
}

/** A path from fixed parts and ids; every id is escaped. */
function path(strings: TemplateStringsArray, ...ids: string[]): string {
  return strings.reduce((result, part, i) => result + part + (i < ids.length ? encodeURIComponent(ids[i]!) : ""), "");
}

interface Problem {
  code?: unknown;
  title?: unknown;
  detail?: unknown;
  errors?: unknown;
}

async function toError(response: Response): Promise<ApiError> {
  let problem: Problem = {};
  if ((response.headers.get("content-type") ?? "").includes("json")) {
    try {
      problem = (await response.json()) as Problem;
    } catch {
      // A body that is not JSON is reported by status alone.
    }
  }

  const fields: Record<string, string[]> = {};
  if (problem.errors && typeof problem.errors === "object") {
    for (const [name, messages] of Object.entries(problem.errors as Record<string, unknown>)) {
      if (Array.isArray(messages)) {
        fields[name] = messages.filter((m): m is string => typeof m === "string");
      }
    }
  }

  const text = (value: unknown) => (typeof value === "string" && value !== "" ? value : undefined);
  return new ApiError(
    response.status,
    text(problem.code) ?? `http_${response.status}`,
    Object.values(fields).flat()[0] ?? text(problem.detail) ?? text(problem.title) ?? `The request failed (${response.status}).`,
    fields,
    text(problem.title),
  );
}

/** The name in a `Content-Disposition: attachment; filename="…"` header, if it has one. */
function attachmentName(header: string | null): string | undefined {
  const name = /filename="([^"]+)"/.exec(header ?? "")?.[1];
  return name === undefined || name.trim() === "" ? undefined : name;
}

const NEWLINE = 0x0a;

/**
 * Reads an export response into a file, counting its lines as they arrive. The
 * API ends a file that stopped at its limit with a `{"next": cursor}` line
 * (docs/decisions/0031); every other line is one trace.
 */
export async function readExport(response: Response): Promise<TraceExport> {
  const chunks: Uint8Array<ArrayBuffer>[] = [];
  let lines = 0;
  const reader = response.body?.getReader();
  for (;;) {
    const read = reader === undefined ? { done: true as const, value: undefined } : await reader.read();
    if (read.done) {
      break;
    }

    const chunk = new Uint8Array(read.value);
    chunks.push(chunk);
    for (let at = chunk.indexOf(NEWLINE); at >= 0; at = chunk.indexOf(NEWLINE, at + 1)) {
      lines += 1;
    }
  }

  const file = new Blob(chunks, { type: "application/x-ndjson" });

  // A cursor line is short; the tail of the file holds all of it.
  const tail = (await file.slice(Math.max(0, file.size - 1024)).text()).trimEnd();
  const last = tail.slice(tail.lastIndexOf("\n") + 1);
  const complete = !last.startsWith('{"next"');
  return {
    file,
    fileName: attachmentName(response.headers.get("content-disposition")) ?? "pulse-traces.jsonl",
    traces: complete ? lines : lines - 1,
    complete,
  };
}

export interface HttpApiOptions {
  /** Defaults to the browser's fetch; tests pass their own. */
  fetch?: typeof fetch;
  /** Called when the session has ended (401), before the error is thrown. */
  onUnauthorized?: () => void;
}

/** The dashboard API over HTTP, on the dashboard's own origin. */
export function createHttpApi(options: HttpApiOptions = {}): PulseApi {
  const send = options.fetch ?? ((input, init) => fetch(input, init));
  let csrf: Promise<string> | null = null;

  const csrfToken = () => {
    csrf ??= request<{ token: string }>("GET", "/auth/csrf").then(
      (body) => body.token,
      (error: unknown) => {
        csrf = null;
        throw error;
      },
    );
    return csrf;
  };

  async function request<T>(method: string, url: string, body?: unknown, signal?: AbortSignal, retried = false): Promise<T> {
    const headers: Record<string, string> = { Accept: "application/json" };
    if (body !== undefined) {
      headers["Content-Type"] = "application/json";
    }

    if (method !== "GET") {
      headers["X-CSRF-Token"] = await csrfToken();
    }

    const response = await send(url, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      credentials: "same-origin",
      cache: "no-store",
      signal,
    });

    if (response.ok) {
      return (response.status === 204 ? undefined : await response.json()) as T;
    }

    const error = await toError(response);
    if (error.code === "csrf_rejected" && !retried) {
      // The session changed since the token was fetched (for example, a new sign-in in another tab).
      csrf = null;
      return request<T>(method, url, body, signal, true);
    }

    if (response.status === 401) {
      csrf = null;
      options.onUnauthorized?.();
    }

    throw error;
  }

  const get = <T>(url: string, signal?: AbortSignal) => request<T>("GET", url, undefined, signal);

  /** A GET whose body is a file, not JSON; failures read like any other call's. */
  async function download(url: string, signal?: AbortSignal): Promise<Response> {
    const response = await send(url, { method: "GET", credentials: "same-origin", cache: "no-store", signal });
    if (response.ok) {
      return response;
    }

    if (response.status === 401) {
      csrf = null;
      options.onUnauthorized?.();
    }

    throw await toError(response);
  }

  return {
    me: (signal) => get("/v1/me", signal),
    providers: (signal) => get("/auth/providers", signal),
    signOut: async () => {
      await request<void>("POST", "/auth/sign-out");
      csrf = null;
    },

    createOrganization: (name) => request("POST", "/v1/organizations", { name }),
    renameOrganization: (id, name) => request("PATCH", path`/v1/organizations/${id}`, { name }),
    members: (id, signal) => get(path`/v1/organizations/${id}/members`, signal),
    addMember: (id, login, role) => request("POST", path`/v1/organizations/${id}/members`, { login, role }),
    changeRole: (id, userId, role) => request("PATCH", path`/v1/organizations/${id}/members/${userId}`, { role }),
    removeMember: (id, userId) => request("DELETE", path`/v1/organizations/${id}/members/${userId}`),
    audit: (id, query: AuditQuery, signal) => get(path`/v1/organizations/${id}/audit` + queryString({ ...query }), signal),
    verifyAudit: (id, signal) => get(path`/v1/organizations/${id}/audit/verify`, signal),

    projects: (id, signal) => get(path`/v1/organizations/${id}/projects`, signal),
    createProject: (id, input) => request("POST", path`/v1/organizations/${id}/projects`, input),
    project: (id, signal) => get(path`/v1/projects/${id}`, signal),
    updateProject: (id, input) => request("PATCH", path`/v1/projects/${id}`, input),
    deleteProject: (id, confirm) => request("DELETE", path`/v1/projects/${id}` + queryString({ confirm })),

    keys: (id, signal) => get(path`/v1/projects/${id}/keys`, signal),
    createKey: (id, name) => request("POST", path`/v1/projects/${id}/keys`, { name }),
    revokeKey: (id, keyId) => request("DELETE", path`/v1/projects/${id}/keys/${keyId}`),

    deadLetters: (id, before, signal) => get(path`/v1/projects/${id}/dead-letters` + queryString({ before }), signal),
    retryDeadLetters: (id, deadLetterId) =>
      request(
        "POST",
        deadLetterId === undefined
          ? path`/v1/projects/${id}/dead-letters/retry`
          : path`/v1/projects/${id}/dead-letters/${deadLetterId}/retry`,
      ),
    deleteDeadLetters: (id, deadLetterId) =>
      request(
        "DELETE",
        deadLetterId === undefined ? path`/v1/projects/${id}/dead-letters` : path`/v1/projects/${id}/dead-letters/${deadLetterId}`,
      ),

    traces: (id, query: TraceQuery, signal) => {
      const { tags, ...rest } = query;
      return get(path`/v1/projects/${id}/traces` + queryString({ ...rest, tag: tags }), signal);
    },
    traceTotals: (id, query: TraceFilterQuery, signal) => {
      const { tags, ...rest } = query;
      return get(path`/v1/projects/${id}/traces/summary` + queryString({ ...rest, tag: tags }), signal);
    },
    exportTraces: async (id, query: ExportQuery, signal) => {
      const { tags, content, ...rest } = query;
      const url = path`/v1/projects/${id}/export` + queryString({ ...rest, tag: tags, content: content ? undefined : "false" });
      return readExport(await download(url, signal));
    },
    trace: (id, traceId, at, signal) => get(path`/v1/projects/${id}/traces/${traceId}` + queryString({ at }), signal),
    spanContent: (id, traceId, spanId, at, signal) =>
      get(path`/v1/projects/${id}/traces/${traceId}/spans/${spanId}` + queryString({ at }), signal),
    sessions: (id, query: SessionQuery, signal) => get(path`/v1/projects/${id}/sessions` + queryString({ ...query }), signal),
    sessionTotals: (id, query: SessionFilterQuery, signal) =>
      get(path`/v1/projects/${id}/sessions/summary` + queryString({ ...query }), signal),
    sessionTurns: (id, query: SessionTurnsQuery, signal) =>
      get(path`/v1/projects/${id}/sessions/turns` + queryString({ ...query }), signal),
    users: (id, query: UserQuery, signal) => get(path`/v1/projects/${id}/users` + queryString({ ...query }), signal),
    userTotals: (id, query: UserFilterQuery, signal) => get(path`/v1/projects/${id}/users/summary` + queryString({ ...query }), signal),
    errors: (id, query: ErrorQuery, signal) => get(path`/v1/projects/${id}/errors` + queryString({ ...query }), signal),
    error: (id, errorId, query: MetricsQuery, signal) =>
      get(path`/v1/projects/${id}/errors/${errorId}` + queryString({ ...query }), signal),
    modelMetrics: (id, query: MetricsQuery, signal) =>
      get(path`/v1/projects/${id}/metrics/models` + queryString({ ...query }), signal),
    privacyMetrics: (id, query: MetricsQuery, signal) =>
      get(path`/v1/projects/${id}/metrics/privacy` + queryString({ ...query }), signal),
    feedbackMetrics: (id, query: MetricsQuery, signal) =>
      get(path`/v1/projects/${id}/metrics/feedback` + queryString({ ...query }), signal),
    prompts: (id, query: PromptQuery, signal) => get(path`/v1/projects/${id}/prompts` + queryString({ ...query }), signal),
    promptVersions: (id, query: PromptVersionsQuery, signal) =>
      get(path`/v1/projects/${id}/prompts/versions` + queryString({ ...query }), signal),
    modelSwap: (id, query: ModelSwapQuery, signal) =>
      get(path`/v1/projects/${id}/simulations/model-swap` + queryString({ ...query }), signal),
    budget: (id, signal) => get(path`/v1/projects/${id}/budget`, signal),
    saveBudget: (id, input) => request("PUT", path`/v1/projects/${id}/budget`, input),
    removeBudget: (id) => request("DELETE", path`/v1/projects/${id}/budget`),
    alerts: (id, signal) => get(path`/v1/projects/${id}/alerts`, signal),
    createAlert: (id, input) => request("POST", path`/v1/projects/${id}/alerts`, input),
    updateAlert: (id, ruleId, input) => request("PUT", path`/v1/projects/${id}/alerts/${ruleId}`, input),
    removeAlert: (id, ruleId) => request("DELETE", path`/v1/projects/${id}/alerts/${ruleId}`),
    rotateAlertSecret: (id, ruleId) => request("POST", path`/v1/projects/${id}/alerts/${ruleId}/secret`),
    testAlert: (id, ruleId) => request("POST", path`/v1/projects/${id}/alerts/${ruleId}/test`),
    evaluators: (id, days, signal) => get(path`/v1/projects/${id}/evaluators` + queryString({ days }), signal),
    createEvaluator: (id, input) => request("POST", path`/v1/projects/${id}/evaluators`, input),
    updateEvaluator: (id, evaluatorId, input) => request("PUT", path`/v1/projects/${id}/evaluators/${evaluatorId}`, input),
    removeEvaluator: (id, evaluatorId) => request("DELETE", path`/v1/projects/${id}/evaluators/${evaluatorId}`),
    previewEvaluator: (id, input, signal) => request("POST", path`/v1/projects/${id}/evaluators/preview`, input, signal),
    checkRecentEvaluator: (id, evaluatorId) => request("POST", path`/v1/projects/${id}/evaluators/${evaluatorId}/check-recent`),
    evalResults: (id, evaluatorId, failedOnly, days, signal) =>
      get(path`/v1/projects/${id}/evaluators/${evaluatorId}/results` + queryString({ failed: failedOnly ? "true" : undefined, days }), signal),
    providerKeys: (id, signal) => get(path`/v1/projects/${id}/provider-keys`, signal),
    setProviderKey: (id, provider, key) => request("PUT", path`/v1/projects/${id}/provider-keys/${provider}`, { key }),
    removeProviderKey: (id, provider) => request("DELETE", path`/v1/projects/${id}/provider-keys/${provider}`),
    replayPreview: (id, traceId, spanId, at, signal) =>
      get(path`/v1/projects/${id}/traces/${traceId}/spans/${spanId}/replay` + queryString({ at }), signal),
    replay: (id, traceId, spanId, input, at, signal) =>
      request("POST", path`/v1/projects/${id}/traces/${traceId}/spans/${spanId}/replay` + queryString({ at }), input, signal),
    prices: (signal) => get("/v1/prices", signal),
    askStatus: (signal) => get("/v1/ask", signal),
    ask: (id, question, signal) => request("POST", path`/v1/projects/${id}/ask`, { question }, signal),
  };
}
