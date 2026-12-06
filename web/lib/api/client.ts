import type { PulseApi } from "./source";
import type { AuditQuery, MetricsQuery, ModelSwapQuery, TraceFilterQuery, TraceQuery } from "./types";

/** A failed API call, from the API's problem document (docs/api/dashboard.md, "Errors"). */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
    message: string,
    readonly fields: Readonly<Record<string, readonly string[]>> = {},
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
  );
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

    keys: (id, signal) => get(path`/v1/projects/${id}/keys`, signal),
    createKey: (id, name) => request("POST", path`/v1/projects/${id}/keys`, { name }),
    revokeKey: (id, keyId) => request("DELETE", path`/v1/projects/${id}/keys/${keyId}`),

    traces: (id, query: TraceQuery, signal) => {
      const { tags, ...rest } = query;
      return get(path`/v1/projects/${id}/traces` + queryString({ ...rest, tag: tags }), signal);
    },
    traceTotals: (id, query: TraceFilterQuery, signal) => {
      const { tags, ...rest } = query;
      return get(path`/v1/projects/${id}/traces/summary` + queryString({ ...rest, tag: tags }), signal);
    },
    trace: (id, traceId, at, signal) => get(path`/v1/projects/${id}/traces/${traceId}` + queryString({ at }), signal),
    spanContent: (id, traceId, spanId, at, signal) =>
      get(path`/v1/projects/${id}/traces/${traceId}/spans/${spanId}` + queryString({ at }), signal),
    modelMetrics: (id, query: MetricsQuery, signal) =>
      get(path`/v1/projects/${id}/metrics/models` + queryString({ ...query }), signal),
    privacyMetrics: (id, query: MetricsQuery, signal) =>
      get(path`/v1/projects/${id}/metrics/privacy` + queryString({ ...query }), signal),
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
    prices: (signal) => get("/v1/prices", signal),
    askStatus: (signal) => get("/v1/ask", signal),
    ask: (id, question, signal) => request("POST", path`/v1/projects/${id}/ask`, { question }, signal),
  };
}
