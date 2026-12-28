/**
 * Budget Guard: the project's budget state, fetched in the background and applied
 * to model calls (docs/decisions/0026).
 *
 * A call never waits for Pulse. The state is fetched at start-up and every
 * `refreshSeconds` (30 by default), and a call reads the last answer. A policy
 * applies only while a budget is exceeded:
 *
 * - `warn`: the call runs; a warning is logged and the span is marked.
 * - `downgrade`: the call goes to the configured cheaper model of the same
 *   provider; a model without a pair is only warned about.
 * - `block`: the call rejects with {@link BudgetExceeded} instead of calling the provider.
 *
 * Until the first answer, and whenever Pulse cannot be reached, nothing is applied
 * (fail open). With `guardOnError: "closed"` an unreachable Pulse counts as an
 * exceeded budget: the last policy seen is applied, or `block` if none was.
 */

import { request as httpRequest } from "node:http";
import { request as httpsRequest } from "node:https";
import { log } from "./log.js";
import type { Span } from "./span.js";
import { VERSION } from "./version.js";

export type GuardAction = "warn" | "downgrade" | "block";
export type GuardReason = "exceeded" | "unreachable";

const MAX_BODY_BYTES = 64 * 1024;
const MIN_REFRESH_SECONDS = 5;
const MAX_REFRESH_SECONDS = 300;
const DEFAULT_REFRESH_SECONDS = 30;
// An answer older than this many refresh intervals is no longer trusted.
const STALE_AFTER = 3;
// The same warning is logged at most once per this many milliseconds.
const WARN_EVERY_MS = 60_000;
// A model id with a date at the end: gpt-4.1-2025-04-14, claude-sonnet-4-5-20250929.
const DATED = /-(\d{4}-\d{2}-\d{2}|\d{8})$/;

const BUDGETS: Readonly<Record<string, string>> = { day: "daily budget", month: "monthly budget" };

const usd = (value: number): string =>
  `$${value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;

export interface BudgetExceededDetails {
  provider: string;
  model: string | null;
  period: string | null;
  spentUsd: number | null;
  limitUsd: number | null;
  unreachable?: boolean;
}

/**
 * What a wrapped client's call rejects with instead of calling the model, when
 * the project's budget is used up and its Budget Guard policy is `block`. Catch
 * it to fall back, queue the work, or tell the user.
 */
export class BudgetExceeded extends Error {
  override readonly name = "BudgetExceeded";
  readonly provider: string;
  readonly model: string | null;
  /** "day" or "month": the budget that is used up. */
  readonly period: string | null;
  readonly spentUsd: number | null;
  readonly limitUsd: number | null;
  /** True when Pulse could not be reached and `guardOnError` is "closed". */
  readonly unreachable: boolean;

  /** `instanceof` also knows the errors of another copy of this package (see `shared.ts`). */
  static override [Symbol.hasInstance](value: unknown): boolean {
    return value instanceof Error && value.name === "BudgetExceeded" && "unreachable" in value;
  }

  constructor(details: BudgetExceededDetails) {
    const target = details.model ? `${details.provider}/${details.model}` : details.provider;
    let reason: string;
    if (details.unreachable === true) {
      reason = `Pulse could not be reached and guardOnError is "closed"`;
    } else {
      const budget = BUDGETS[details.period ?? ""] ?? "budget";
      const limit = details.limitUsd === null ? "" : ` of ${usd(details.limitUsd)}`;
      const spent = details.spentUsd === null ? "" : ` (${usd(details.spentUsd)} spent)`;
      reason = `the ${budget}${limit} is used up${spent}`;
    }

    super(`Pulse Budget Guard: ${reason}, so ${target} was not called.`);
    this.provider = details.provider;
    this.model = details.model;
    this.period = details.period;
    this.spentUsd = details.spentUsd;
    this.limitUsd = details.limitUsd;
    this.unreachable = details.unreachable === true;
  }
}

/** What the guard does to one call. */
export interface Decision {
  action: GuardAction;
  reason: GuardReason;
  period: string | null;
  /** downgrade: the model to call instead, and the one the app asked for. */
  model?: string;
  requestedModel?: string;
  /** block: what the call rejects with. */
  error?: BudgetExceeded;
}

/** Marks the call's span with what the guard did. */
export function annotate(span: Span, decision: Decision): void {
  span.setAttribute("pulse.guard.action", decision.action);
  span.setAttribute("pulse.guard.reason", decision.reason);
  if (decision.period !== null) {
    span.setAttribute("pulse.guard.period", decision.period);
  }

  if (decision.requestedModel !== undefined) {
    span.setAttribute("pulse.guard.requested_model", decision.requestedModel);
  }
}

/** A downgrade pair: calls to `from` go to `to`. */
export interface Downgrade {
  provider: string;
  from: string;
  to: string;
}

/** An answer of `GET /v1/guard`. */
export interface GuardState {
  active: boolean;
  state: string;
  period: string | null;
  policy: string | null;
  spentUsd: number | null;
  limitUsd: number | null;
  downgrades: readonly Downgrade[];
  refreshSeconds: number;
}

const text = (value: unknown): string | null => (typeof value === "string" && value !== "" ? value : null);
const number = (value: unknown): number | null => (typeof value === "number" && Number.isFinite(value) ? value : null);

/** The state in a response body, or `null` if it is not one. Unknown fields are ignored. */
export function parseGuardState(body: string): GuardState | null {
  let data: unknown;
  try {
    data = JSON.parse(body);
  } catch {
    return null;
  }

  if (typeof data !== "object" || data === null || Array.isArray(data)) {
    return null;
  }

  const fields = data as Record<string, unknown>;
  if (typeof fields.active !== "boolean") {
    return null;
  }

  const downgrades: Downgrade[] = [];
  for (const pair of Array.isArray(fields.downgrades) ? fields.downgrades : []) {
    const { provider, from, to } = (pair ?? {}) as Record<string, unknown>;
    if (typeof provider === "string" && typeof from === "string" && typeof to === "string") {
      downgrades.push({ provider, from, to });
    }
  }

  const refresh = number(fields.refreshSeconds);
  return {
    active: fields.active,
    state: text(fields.state) ?? "ok",
    period: text(fields.period),
    policy: text(fields.policy),
    spentUsd: number(fields.spentUsd),
    limitUsd: number(fields.limitUsd),
    downgrades,
    refreshSeconds: refresh === null ? DEFAULT_REFRESH_SECONDS : Math.min(MAX_REFRESH_SECONDS, Math.max(MIN_REFRESH_SECONDS, refresh)),
  };
}

/** One answer of the guard endpoint: the status and the body, "" when it was larger than 64 KiB. */
interface Answer {
  status: number;
  body: string;
}

type Get = (url: string, headers: Record<string, string>, timeoutMs: number, signal: AbortSignal) => Promise<Answer>;

export interface GuardOptions {
  url: string;
  apiKey: string;
  onError: "open" | "closed";
  /** How long one request may take. */
  timeoutMs: number;
  /** Sends requests instead of `node:http(s)`, such as through a proxy. */
  fetch?: typeof fetch | undefined;
  /** A clock in milliseconds; `performance.now` by default. */
  now?: () => number;
  /** A number in [0, 1) for jitter; `Math.random` by default. */
  random?: () => number;
}

/** Keeps the project's guard state fresh in the background and decides what to do with each call. */
export class Guard {
  private readonly headers: Record<string, string>;
  private readonly now: () => number;
  private readonly random: () => number;
  private last: GuardState | null = null;
  private fetchedAt: number | null = null;
  private failures = 0;
  private refusedLogged = false;
  private readonly warnedAt = new Map<string, number>();
  private timer: ReturnType<typeof setTimeout> | null = null;
  private inFlight: AbortController | null = null;
  private started = false;
  private stopped = false;

  constructor(private readonly options: GuardOptions) {
    this.headers = {
      Authorization: `Bearer ${options.apiKey}`,
      Accept: "application/json",
      "User-Agent": `pulse-llm-typescript/${VERSION}`,
    };
    this.now = options.now ?? (() => performance.now());
    this.random = options.random ?? Math.random;
  }

  /** The last answer, if any. */
  get state(): GuardState | null {
    return this.last;
  }

  /**
   * Starts the background refresh; the first request goes out on the next turn of
   * the event loop. Its timers never keep the process alive, so a script that ends
   * right after `init` ends at once.
   */
  start(): void {
    if (this.started || this.stopped) {
      return;
    }

    this.started = true;
    this.schedule(0);
  }

  /** Stops refreshing and cancels a request in flight. */
  stop(): void {
    this.stopped = true;
    if (this.timer !== null) {
      clearTimeout(this.timer);
      this.timer = null;
    }

    this.inFlight?.abort();
  }

  /** Fetches the state once. Resolves to whether Pulse answered; never rejects. */
  async refresh(): Promise<boolean> {
    let status = 0;
    let state: GuardState | null = null;
    const controller = new AbortController();
    this.inFlight = controller;
    try {
      const get = this.options.fetch === undefined ? nodeGet : fetchGet(this.options.fetch);
      const answer = await get(this.options.url, this.headers, this.options.timeoutMs, controller.signal);
      status = answer.status;
      if (status === 200) {
        state = parseGuardState(answer.body);
      }
    } catch (error) {
      log.debug(`could not fetch the budget guard state (${error instanceof Error ? error.message : String(error)})`);
    } finally {
      if (this.inFlight === controller) {
        this.inFlight = null;
      }
    }

    if (state !== null) {
      this.last = state;
      this.fetchedAt = this.now();
      this.failures = 0;
      return true;
    }

    this.failures += 1;
    if ((status === 401 || status === 403) && !this.refusedLogged) {
      this.refusedLogged = true;
      log.warn(`Pulse refused the API key when reading the budget guard state (HTTP ${status})`);
    } else if (status !== 0 && status !== 401 && status !== 403) {
      log.debug(`the budget guard state request answered HTTP ${status}`);
    }

    return false;
  }

  /** What to do with a call to `provider`/`model`: `null` to let it run as asked. */
  decide(provider: string, model: string | null): Decision | null {
    const state = this.last;
    const interval = (state?.refreshSeconds ?? DEFAULT_REFRESH_SECONDS) * 1000;
    const stale = this.fetchedAt === null || this.now() - this.fetchedAt > STALE_AFTER * interval;
    if (stale) {
      if (this.failures === 0 || this.options.onError === "open") {
        return null; // not answered yet, or fail open
      }

      const policy = state !== null && state.active && state.policy !== null ? state.policy : "block";
      return this.act(policy, "unreachable", provider, model, state);
    }

    if (state === null || !state.active || state.state !== "exceeded") {
      return null;
    }

    return this.act(state.policy ?? "warn", "exceeded", provider, model, state);
  }

  /** Applies `policy`; `state` is the last answer, which is out of date when Pulse is unreachable. */
  private act(policy: string, reason: GuardReason, provider: string, model: string | null, state: GuardState | null): Decision {
    const current = reason === "exceeded" ? state : null;
    const period = current?.period ?? null;
    if (policy === "block") {
      const error = new BudgetExceeded({
        provider,
        model,
        period,
        spentUsd: current?.spentUsd ?? null,
        limitUsd: current?.limitUsd ?? null,
        unreachable: current === null,
      });
      return { action: "block", reason, period, error };
    }

    const why = describe(current);
    if (policy === "downgrade" && model !== null && state !== null) {
      const cheaper = replacement(provider, model, state.downgrades);
      if (cheaper !== null) {
        this.warn(`downgrade:${provider}/${model}`, `${why}; calling ${provider}/${cheaper} instead of ${model}`);
        return { action: "downgrade", reason, period, model: cheaper, requestedModel: model };
      }
    }

    this.warn(`warn:${reason}`, `${why}; calls continue`);
    return { action: "warn", reason, period };
  }

  private warn(key: string, message: string): void {
    const now = this.now();
    const last = this.warnedAt.get(key);
    if (last !== undefined && now - last < WARN_EVERY_MS) {
      return;
    }

    this.warnedAt.set(key, now);
    log.warn(message);
  }

  private async tick(): Promise<void> {
    const answered = await this.refresh();
    if (this.stopped) {
      return;
    }

    let seconds = this.last?.refreshSeconds ?? DEFAULT_REFRESH_SECONDS;
    if (!answered) {
      seconds = Math.min(seconds, 2 ** Math.min(this.failures, 5));
    }

    // A little jitter keeps many processes from asking at the same instant.
    this.schedule(seconds * 1000 * (0.9 + this.random() * 0.2));
  }

  private schedule(delayMs: number): void {
    this.timer = setTimeout(() => void this.tick(), delayMs);
    this.timer.unref();
  }
}

/**
 * The default request: `node:http(s)` on its own connection, whose socket does
 * not keep the process alive. Only a connection still being opened does, and the
 * timeout closes it: an address that never answers holds up the end of a process
 * for at most `timeoutMs`. (The global `fetch` cannot cancel a connection being
 * opened, which can hold a process for more than 20 seconds.)
 */
const nodeGet: Get = (url, headers, timeoutMs, signal) =>
  new Promise<Answer>((resolve, reject) => {
    const target = new URL(url);
    const send = target.protocol === "https:" ? httpsRequest : httpRequest;
    const request = send(target, { method: "GET", headers, agent: false, signal, timeout: timeoutMs }, (response) => {
      const chunks: Buffer[] = [];
      let size = 0;
      const status = response.statusCode ?? 0;
      response.on("data", (chunk: Buffer) => {
        size += chunk.length;
        if (size > MAX_BODY_BYTES) {
          response.destroy();
          resolve({ status, body: "" });
          return;
        }

        chunks.push(chunk);
      });
      response.on("end", () => resolve({ status, body: Buffer.concat(chunks).toString("utf8") }));
      response.on("error", reject);
    });
    request.on("socket", (socket) => socket.unref());
    request.on("timeout", () => request.destroy(new Error(`no answer within ${timeoutMs} ms`)));
    request.on("error", reject);
    request.end();
  });

/** A request through the configured `fetch`. */
function fetchGet(send: typeof fetch): Get {
  return async (url, headers, timeoutMs, signal) => {
    const response = await send(url, { method: "GET", headers, signal: AbortSignal.any([signal, AbortSignal.timeout(timeoutMs)]) });
    if (response.status !== 200 || response.body === null) {
      await response.body?.cancel();
      return { status: response.status, body: "" };
    }

    const reader = response.body.getReader();
    const chunks: Uint8Array[] = [];
    let size = 0;
    for (;;) {
      const { done, value } = await reader.read();
      if (done) {
        break;
      }

      size += value.byteLength;
      if (size > MAX_BODY_BYTES) {
        await reader.cancel();
        return { status: response.status, body: "" };
      }

      chunks.push(value);
    }

    return { status: response.status, body: Buffer.concat(chunks).toString("utf8") };
  };
}

/** The cheaper model paired with `model`, matching dated ids and Gemini's `models/` prefix too. */
function replacement(provider: string, model: string, pairs: readonly Downgrade[]): string | null {
  const prefix = model.startsWith("models/") ? "models/" : "";
  const bare = model.slice(prefix.length);
  const undated = bare.replace(DATED, "");
  const name = provider.toLowerCase();
  for (const pair of pairs) {
    if (pair.provider === name && (pair.from === bare || pair.from === undated)) {
      return prefix + pair.to;
    }
  }

  return null;
}

function describe(state: GuardState | null): string {
  if (state === null) {
    return `Pulse cannot be reached and guardOnError is "closed"`;
  }

  const budget = BUDGETS[state.period ?? ""] ?? "budget";
  const limit = state.limitUsd === null ? "" : ` of ${usd(state.limitUsd)}`;
  return `the ${budget}${limit} is used up`;
}
