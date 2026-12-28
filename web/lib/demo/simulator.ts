/**
 * Synthetic traffic for the demo: a support assistant that answers tickets,
 * triages and summarises them, translates replies and handles refunds, calling
 * models from three providers through multi-step flows. It has busy afternoons
 * and quiet nights, the odd slow call, two provider incidents a day (one with
 * errors, one slow), customers who rate an answer now and then, and personal
 * data in its prompts, already masked by Privacy Shield.
 *
 * Everything is a pure function of time. The traces of a minute come from a
 * random generator seeded with that minute, so any window can be generated on
 * its own, it is the same for every visitor, and the stream never runs out.
 * Trace ids carry their minute, so a trace can be generated again from its id.
 *
 * This file has no imports: examples/simulator runs it directly with Node.
 */

export type SpanKind = "llm" | "tool" | "retrieval" | "chain" | "agent";
export type SpanStatus = "ok" | "error";

/** One step of a trace; `steps[0]` is the root. Times are relative to the trace start. */
export interface Step {
  kind: SpanKind;
  name: string;
  /** Index of the parent step, -1 for the root. */
  parent: number;
  offsetMs: number;
  durationMs: number;
  status: SpanStatus;
  errorMessage: string | null;
  provider: string | null;
  model: string | null;
  inputTokens: number | null;
  outputTokens: number | null;
  /** The parts of `inputTokens` read from and written to the provider's prompt cache; null without the cache. */
  cacheReadTokens: number | null;
  cacheWriteTokens: number | null;
  /** How long a streamed call took to its first token; null for a call that did not stream. */
  firstTokenMs: number | null;
  /** What Budget Guard did to this call; null when it did nothing. */
  guard: StepGuard | null;
  /** The prompt template a model call was made with; null for other steps and calls without one. */
  prompt: StepPrompt | null;
}

/** A prompt template and its version, as the app names them (docs/decisions/0048). */
export interface StepPrompt {
  name: string;
  version: string | null;
}

/** Budget Guard's mark on a call once the day's budget is used up: always the daily budget, never Pulse being unreachable. */
export interface StepGuard {
  action: "warn" | "downgrade";
  /** For a downgrade, the model the app asked for; the step's model is the one called. */
  requestedModel: string | null;
}

export interface TracePlan {
  minute: number;
  /** Position within the minute, by start time. */
  index: number;
  startMs: number;
  durationMs: number;
  name: string;
  userRef: string;
  sessionRef: string | null;
  tags: string[];
  metadata: Record<string, string>;
  /** Which ticket the trace is about; picks the content of its spans. */
  ticket: number;
  steps: Step[];
}

export const MINUTE_MS = 60_000;
export const HOUR_MS = 60 * MINUTE_MS;
export const DAY_MS = 24 * HOUR_MS;

const SEED = 0x70756c73; // "puls"

// --- Randomness ---------------------------------------------------------------

function fmix(value: number): number {
  let h = value >>> 0;
  h ^= h >>> 16;
  h = Math.imul(h, 0x85ebca6b);
  h ^= h >>> 13;
  h = Math.imul(h, 0xc2b2ae35);
  h ^= h >>> 16;
  return h >>> 0;
}

/** A 32-bit hash of up to four integers, stable across runs and machines. */
export function hash(a: number, b = 0, c = 0, d = 0): number {
  let h = fmix(SEED ^ a);
  h = fmix(h ^ Math.imul(b + 0x9e3779b9, 0x27d4eb2d));
  h = fmix(h ^ Math.imul(c + 0x7f4a7c15, 0x165667b1));
  h = fmix(h ^ Math.imul(d + 0x94d049bb, 0x2c1b3c6d));
  return h;
}

export type Random = () => number;

/** Mulberry32: a small, fast generator of numbers in [0, 1). */
export function random(seed: number): Random {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let t = state;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

const between = (r: Random, low: number, high: number) => low + (high - low) * r();
const int = (r: Random, low: number, high: number) => Math.floor(between(r, low, high + 1));

function pick<T>(r: Random, items: readonly T[]): T {
  return items[Math.floor(r() * items.length)]!;
}

function weighted<T>(r: Random, items: readonly (readonly [T, number])[]): T {
  const total = items.reduce((sum, [, weight]) => sum + weight, 0);
  let roll = r() * total;
  for (const [item, weight] of items) {
    roll -= weight;
    if (roll < 0) {
      return item;
    }
  }

  return items[items.length - 1]![0];
}

/** A standard normal number (Box–Muller). */
function normal(r: Random): number {
  const u = 1 - r();
  return Math.sqrt(-2 * Math.log(u)) * Math.cos(2 * Math.PI * r());
}

function poisson(r: Random, mean: number): number {
  const limit = Math.exp(-mean);
  let count = 0;
  let product = r();
  while (product > limit) {
    count += 1;
    product *= r();
  }

  return count;
}

const hex8 = (value: number) => (value >>> 0).toString(16).padStart(8, "0");

// --- Trace ids ------------------------------------------------------------------
// 12 random hex digits, then the minute scrambled by an invertible mix, then the
// index in the minute, then 10 more random digits: ids look random, and the
// minute and index can be read back.

function scramble(value: number): number {
  let x = value >>> 0;
  x ^= x >>> 16;
  x = Math.imul(x, 0x7feb352d) >>> 0;
  x ^= x >>> 15;
  x = Math.imul(x, 0x846ca68b) >>> 0;
  x ^= x >>> 16;
  return x >>> 0;
}

/** The inverse of an odd number modulo 2^32 (Newton's iteration). */
function inverse(odd: number): number {
  let x = odd >>> 0;
  for (let i = 0; i < 5; i++) {
    x = Math.imul(x, 2 - Math.imul(odd, x)) >>> 0;
  }

  return x >>> 0;
}

/** Undoes `x ^= x >>> shift`. */
function unshift(value: number, shift: number): number {
  let x = value >>> 0;
  for (let done = shift; done < 32; done += shift) {
    x = (value ^ (x >>> shift)) >>> 0;
  }

  return x >>> 0;
}

const INVERSE_1 = inverse(0x7feb352d);
const INVERSE_2 = inverse(0x846ca68b);

function unscramble(value: number): number {
  let x = unshift(value, 16);
  x = Math.imul(x, INVERSE_2) >>> 0;
  x = unshift(x, 15);
  x = Math.imul(x, INVERSE_1) >>> 0;
  return unshift(x, 16);
}

export function traceIdOf(plan: Pick<TracePlan, "minute" | "index">): string {
  const { minute, index } = plan;
  const head = (hex8(hash(minute, index, 1)) + hex8(hash(minute, index, 2))).slice(0, 12);
  const tail = (hex8(hash(minute, index, 3)) + hex8(hash(minute, index, 4))).slice(0, 10);
  return head + hex8(scramble(minute)) + index.toString(16).padStart(2, "0") + tail;
}

/** The minute and index a trace id was made from, or null for an id this simulator did not make. */
export function decodeTraceId(traceId: string): { minute: number; index: number } | null {
  if (!/^[0-9a-f]{32}$/.test(traceId)) {
    return null;
  }

  const minute = unscramble(Number.parseInt(traceId.slice(12, 20), 16));
  const index = Number.parseInt(traceId.slice(20, 22), 16);
  return traceIdOf({ minute, index }) === traceId ? { minute, index } : null;
}

/** A user's chat traces of the same stretch of this many minutes share a session. */
export const SESSION_MINUTES = 45;

const USER_BITS = 12;
const STRETCH_MASK = 0xfffff;

/** The session of a user's traces in one stretch: both can be read back from it, like a trace id's minute. */
function sessionRefOf(user: number, stretch: number): string {
  return "sess_" + scramble((((stretch & STRETCH_MASK) << USER_BITS) | user) >>> 0).toString(36).padStart(7, "0");
}

/** The stretch of minutes a session's traces started in, or null when the demo never made such a ref. */
export function decodeSessionRef(sessionRef: string): { stretch: number; userRef: string } | null {
  const digits = /^sess_([0-9a-z]{7})$/.exec(sessionRef)?.[1];
  const value = digits === undefined ? NaN : Number.parseInt(digits, 36);
  if (!(value <= 0xffffffff)) {
    return null;
  }

  const packed = unscramble(value);
  const user = packed & ((1 << USER_BITS) - 1);
  return user < USERS ? { stretch: packed >>> USER_BITS, userRef: userRefOf(user) } : null;
}

export function spanIdOf(plan: Pick<TracePlan, "minute" | "index">, step: number): string {
  return hex8(hash(plan.minute, plan.index, 100 + step, 1)) + hex8(hash(plan.minute, plan.index, 100 + step, 2));
}

// --- Models -----------------------------------------------------------------------

/**
 * USD per million tokens, as in the seed price list (src/Pulse.Data/Seed/model-prices.json):
 * input, output, input read from the prompt cache and written to it. Without a
 * cache price, cached input costs the input price (docs/decisions/0042).
 */
export const PRICES: Readonly<
  Record<string, { provider: string; input: number; output: number; cacheRead: number | null; cacheWrite: number | null }>
> = {
  "claude-sonnet-5-5": { provider: "anthropic", input: 2, output: 10, cacheRead: 0.1, cacheWrite: 2.5 },
  "claude-haiku-5-5": { provider: "anthropic", input: 0.1, output: 0.5, cacheRead: 0.01, cacheWrite: 0.125 },
  "gpt-4.1": { provider: "openai", input: 2, output: 8, cacheRead: 0.5, cacheWrite: null },
  "gpt-5-mini": { provider: "openai", input: 0.25, output: 2, cacheRead: 0.025, cacheWrite: null },
  "gpt-5-nano": { provider: "openai", input: 0.05, output: 0.4, cacheRead: 0.005, cacheWrite: null },
  "gemini-2.5-flash": { provider: "google", input: 0.3, output: 2.5, cacheRead: 0.03, cacheWrite: null },
};

/**
 * The system prompts the simulated app marks for the prompt cache, by call:
 * their size in tokens, sent before the rest of the input. Most calls read the
 * prompt from the cache; when it has expired, the call writes it again.
 */
export const CACHED_PROMPTS: Readonly<Record<string, { tokens: number; missRate: number }>> = {
  draft_answer: { tokens: 1_400, missRate: 0.08 },
  final_answer: { tokens: 1_400, missRate: 0.08 },
  plan: { tokens: 1_100, missRate: 0.12 },
  reply: { tokens: 1_100, missRate: 0.12 },
};

/** Time to the first token and per generated token; real calls vary around these. */
export const SPEED: Readonly<Record<string, { firstTokenMs: number; msPerToken: number }>> = {
  "claude-sonnet-5-5": { firstTokenMs: 650, msPerToken: 11 },
  "claude-haiku-5-5": { firstTokenMs: 260, msPerToken: 4 },
  "gpt-4.1": { firstTokenMs: 520, msPerToken: 13 },
  "gpt-5-mini": { firstTokenMs: 700, msPerToken: 8 },
  "gpt-5-nano": { firstTokenMs: 300, msPerToken: 3 },
  "gemini-2.5-flash": { firstTokenMs: 380, msPerToken: 5 },
};

/** The calls whose answer a person reads as it is written; the app streams these and waits for the others. */
const STREAMED: ReadonlySet<string> = new Set(["draft_answer", "final_answer", "reply", "translate"]);

const round8 = (value: number) => Math.round(value * 1e8) / 1e8;

/** What a call costs, in US dollars, as the worker prices it: cached input at the cache prices. */
export function costUsd(model: string, inputTokens: number, outputTokens: number, read = 0, written = 0): number {
  const price = PRICES[model];
  if (price === undefined) {
    return 0;
  }

  const input =
    (inputTokens - read - written) * price.input +
    read * (price.cacheRead ?? price.input) +
    written * (price.cacheWrite ?? price.input);
  return round8((input + outputTokens * price.output) / 1_000_000);
}

/** What a step cost; 0 for a step that is not a model call. */
export function stepCost(step: Step): number {
  return step.model === null
    ? 0
    : costUsd(step.model, step.inputTokens ?? 0, step.outputTokens ?? 0, step.cacheReadTokens ?? 0, step.cacheWriteTokens ?? 0);
}

/** What the prompt cache saved a step against the plain input price, negative when it wrote more than it read; null without the cache. */
export function cacheSavedUsd(step: Step): number | null {
  if (step.model === null || PRICES[step.model] === undefined || (step.cacheReadTokens === null && step.cacheWriteTokens === null)) {
    return null;
  }

  const input = step.inputTokens ?? 0;
  return round8(costUsd(step.model, input, 0) - costUsd(step.model, input, 0, step.cacheReadTokens ?? 0, step.cacheWriteTokens ?? 0));
}

/**
 * The demo project's budget. A weekday's traffic costs a little more than the
 * daily limit, so on busy days the forecast heads over it from the afternoon
 * and the limit is reached around 20:00 UTC; weekends stay well under it. The
 * month, with the evenings downgraded, ends below its limit.
 */
export const BUDGET_USD = { monthly: 4_500, daily: 140 } as const;

/**
 * The demo budget's downgrade policy, as the SDK in the simulated app applies
 * it: once the day's budget is used up, a call to one of these models goes to
 * its cheaper pair, and a call to any other model runs with a warning.
 */
export const DOWNGRADES: Readonly<Record<string, string>> = {
  "gpt-4.1": "gpt-5-mini",
  "claude-sonnet-5-5": "claude-haiku-5-5",
};

const RATE_LIMITED: Readonly<Record<string, string>> = {
  openai: "RateLimitError: Error code: 429 - Rate limit reached for requests",
  anthropic: "OverloadedError: Error code: 529 - Overloaded",
  google: "ResourceExhausted: 429 Resource has been exhausted (e.g. check quota)",
};

// --- Traffic ------------------------------------------------------------------------

/** Expected traces per minute: busiest mid-afternoon UTC, quieter at night and at weekends. */
export function ratePerMinute(minute: number): number {
  const date = new Date(minute * MINUTE_MS);
  const hour = date.getUTCHours() + date.getUTCMinutes() / 60;
  const weekend = date.getUTCDay() === 0 || date.getUTCDay() === 6;
  const daytime = 0.45 + 0.55 * Math.exp(-(((hour - 14.5) / 5) ** 2));
  const drift = 1 + 0.12 * Math.sin(minute / 23) * Math.sin(minute / 61);
  return 30 * daytime * (weekend ? 0.65 : 1) * drift;
}

export interface Incident {
  startMinute: number;
  endMinute: number;
  provider: string;
  /** "errors": about a third of the provider's calls fail; "slow": its calls take three times as long. */
  effect: "errors" | "slow";
}

const incidentCache = new Map<number, Incident[]>();

/** The two incidents of a UTC day (counted from the epoch). */
export function incidentsOn(day: number): Incident[] {
  const cached = incidentCache.get(day);
  if (cached !== undefined) {
    return cached;
  }

  const r = random(hash(day, 0x1ac));
  const providers = ["openai", "anthropic", "google"];
  const errorsAt = day * 1440 + int(r, 9 * 60, 19 * 60);
  const slowAt = day * 1440 + int(r, 60, 22 * 60);
  const incidents: Incident[] = [
    { startMinute: errorsAt, endMinute: errorsAt + int(r, 12, 28), provider: pick(r, providers), effect: "errors" },
    { startMinute: slowAt, endMinute: slowAt + int(r, 20, 45), provider: pick(r, providers), effect: "slow" },
  ];
  incidentCache.set(day, incidents);
  return incidents;
}

function incidentAt(minute: number, provider: string): Incident | undefined {
  return incidentsOn(Math.floor(minute / 1440)).find(
    (incident) => incident.provider === provider && minute >= incident.startMinute && minute < incident.endMinute,
  );
}

/** A bug that a release brings each day, and the hotfix that ends it an hour or two later. */
export interface Release {
  startMinute: number;
  endMinute: number;
  /** The step that starts to fail. */
  step: string;
  /** The field its data no longer has. */
  field: string;
}

const RELEASED_STEPS = ["rerank", "lookup_order", "vector_search", "check_order", "search_help_center"];
const RELEASED_FIELDS = ["locale", "sku", "warehouse_id", "currency", "tax_code", "carrier", "updated_at", "score"];

/**
 * The release of a UTC day (counted from the epoch), out around lunchtime. No
 * two days within the retention break the same field of the same step, so each
 * brings an error nobody has seen before (docs/decisions/0055).
 */
export function releaseOn(day: number): Release {
  const r = random(hash(day, 0x4e1));
  const startMinute = day * 1440 + int(r, 12 * 60, 13 * 60);
  return {
    startMinute,
    endMinute: startMinute + int(r, 50, 130),
    step: RELEASED_STEPS[day % RELEASED_STEPS.length]!,
    field: RELEASED_FIELDS[day % RELEASED_FIELDS.length]!,
  };
}

/** How often the broken step fails while the release is out. */
const RELEASE_FAILURES = 0.12;

/** The failure a day's release gives this step of a trace, or null. Its draws are its own, as for the first token. */
function brokenByRelease(ctx: Ctx, name: string): string | null {
  const release = releaseOn(Math.floor(ctx.minute / 1440));
  if (name !== release.step || ctx.minute < release.startMinute || ctx.minute >= release.endMinute) {
    return null;
  }

  const r = random(hash(ctx.seed, ctx.steps.length, 55));
  return r() < RELEASE_FAILURES ? `KeyError: record ${int(r, 10_000, 99_999)} has no field "${release.field}"` : null;
}

const USERS = 420;

export function userRefOf(user: number): string {
  return "user_" + hash(user, 0x05e7).toString(36).padStart(7, "0").slice(-6);
}

// --- Flows ----------------------------------------------------------------------------

/** A trace being built: steps so far, the clock since its start, and the step new steps belong to. */
interface Ctx {
  r: Random;
  minute: number;
  steps: Step[];
  cursor: number;
  parent: number;
  failed: string | null;
  /** Whether Budget Guard acts on the day's used-up budget. */
  guarded: boolean;
  /** Seeds the prompt-cache draws, apart from `r` so that they change none of its draws. */
  seed: number;
}

function step(ctx: Ctx, fields: Pick<Step, "kind" | "name"> & Partial<Step>): Step {
  ctx.cursor += int(ctx.r, 3, 30);
  const created: Step = {
    parent: ctx.parent,
    offsetMs: ctx.cursor,
    durationMs: 1,
    status: "ok",
    errorMessage: null,
    provider: null,
    model: null,
    inputTokens: null,
    outputTokens: null,
    cacheReadTokens: null,
    cacheWriteTokens: null,
    firstTokenMs: null,
    guard: null,
    prompt: null,
    ...fields,
  };
  ctx.steps.push(created);
  ctx.cursor += created.durationMs;
  return created;
}

/** The prompt template behind each kind of call; the others are sent without one. */
const PROMPTS: Readonly<Record<string, string>> = {
  draft_answer: "support_reply",
  final_answer: "support_reply",
  classify: "classify_ticket",
  summarize: "summarize_thread",
};

/** Version 1 of support_reply went live on Tuesday 29 September 2026 at 14:00 UTC; a new version follows every Tuesday. */
const FIRST_ROLLOUT_MS = Date.UTC(2026, 8, 29, 14);
const WEEK_MS = 7 * DAY_MS;
/** A new version reaches a growing share of the traces over this long, then all of them. */
export const ROLLOUT_MS = 6 * HOUR_MS;

/**
 * The support_reply version live at `atMs` for a trace that draws `pick` in
 * [0, 1): during a rollout the traces whose pick is below the share already
 * moved get the new version.
 */
export function supportReplyVersion(atMs: number, pick: number): number {
  const week = Math.floor((atMs - FIRST_ROLLOUT_MS) / WEEK_MS);
  const into = atMs - FIRST_ROLLOUT_MS - week * WEEK_MS;
  const version = into < ROLLOUT_MS && pick >= into / ROLLOUT_MS ? week : week + 1;
  return Math.max(1, version);
}

/** The start of the rollout of support_reply `version`. */
export function rolloutOf(version: number): number {
  return FIRST_ROLLOUT_MS + (version - 1) * WEEK_MS;
}

/**
 * Even versions of support_reply ask for replies under 160 characters and show
 * the model examples of them: more tokens in and about a third fewer out, for
 * about the same cost per call (input costs a fifth of output on these models),
 * replies that come sooner, and some that read as curt.
 */
export function isBrief(prompt: StepPrompt | null): boolean {
  return prompt?.name === "support_reply" && Number(prompt.version) % 2 === 0;
}

const BRIEF_OUTPUT_SHARE = 0.62;
/** Example tokens in for each output token a brief reply saves. */
const BRIEF_EXAMPLES_PER_SAVED_TOKEN = 5.3;

function promptOf(ctx: Ctx, name: string): StepPrompt | null {
  const prompt = PROMPTS[name];
  switch (prompt) {
    case undefined:
      return null;
    case "support_reply": {
      // Drawn apart from `r`, so the prompt changes none of the trace's other draws.
      const pick = random(hash(ctx.seed, 17))();
      return { name: prompt, version: String(supportReplyVersion(ctx.minute * MINUTE_MS, pick)) };
    }
    case "classify_ticket":
      return { name: prompt, version: "3" };
    default:
      return { name: prompt, version: null };
  }
}

/**
 * A model call, retried `retries` times after a failure. Returns false if it
 * finally failed. Once the day's budget is used up, Budget Guard sends it to
 * the cheaper model paired with `requested`, or lets it run with a warning;
 * the prompt and the random draws stay the same.
 */
function call(ctx: Ctx, name: string, requested: string, input: [number, number], output: [number, number], retries = 0): boolean {
  const { r, minute } = ctx;
  const model = ctx.guarded ? (DOWNGRADES[requested] ?? requested) : requested;
  const guard: StepGuard | null = !ctx.guarded
    ? null
    : model === requested
      ? { action: "warn", requestedModel: null }
      : { action: "downgrade", requestedModel: requested };
  const provider = PRICES[model]!.provider;
  const speed = SPEED[model]!;
  const incident = incidentAt(minute, provider);
  const prompt = promptOf(ctx, name);
  const brief = isBrief(prompt);
  for (let attempt = 0; ; attempt++) {
    // The same draws in the same order for every version: only what they become differs.
    const drawnInput = int(r, input[0], input[1]);
    const drawnOutput = int(r, output[0], output[1]);
    const outputTokens = brief ? Math.round(drawnOutput * BRIEF_OUTPUT_SHARE) : drawnOutput;
    const inputTokens = drawnInput + (brief ? Math.round((drawnOutput - outputTokens) * BRIEF_EXAMPLES_PER_SAVED_TOKEN) : 0);
    const slow = (incident?.effect === "slow" ? between(r, 2.2, 3.6) : 1) * (r() < 0.015 ? between(r, 2.5, 5) : 1);
    const durationMs = Math.round((speed.firstTokenMs + outputTokens * speed.msPerToken) * Math.exp(0.22 * normal(r)) * slow);
    const failed = r() < (incident?.effect === "errors" ? 0.32 : 0.007);
    if (!failed) {
      const cached = CACHED_PROMPTS[name];
      const firstTokenMs = STREAMED.has(name) ? firstTokenOf(ctx, model, outputTokens, durationMs, attempt) : null;
      if (cached === undefined) {
        step(ctx, { kind: "llm", name, provider, model, inputTokens, outputTokens, durationMs, firstTokenMs, guard, prompt });
      } else {
        const miss = random(hash(ctx.seed, ctx.steps.length, attempt))() < cached.missRate;
        step(ctx, {
          kind: "llm",
          name,
          provider,
          model,
          inputTokens: inputTokens + cached.tokens,
          outputTokens,
          durationMs,
          firstTokenMs,
          guard,
          prompt,
          cacheReadTokens: miss ? 0 : cached.tokens,
          cacheWriteTokens: miss ? cached.tokens : 0,
        });
      }

      return true;
    }

    const timeout = r() < 0.15;
    const errorMessage = timeout ? "APITimeoutError: Request timed out after 30 s" : RATE_LIMITED[provider]!;
    step(ctx, {
      kind: "llm",
      name,
      provider,
      model,
      guard,
      prompt,
      inputTokens: 0,
      outputTokens: 0,
      durationMs: timeout ? 30_000 : int(r, 80, 420),
      status: "error",
      errorMessage,
    });
    if (attempt >= retries) {
      ctx.failed = errorMessage;
      return false;
    }

    ctx.cursor += int(r, 300, 1500); // back off before the retry
  }
}

/**
 * When the first token of a streamed call arrived: the part of the call its
 * model waits before writing, a little earlier or later than usual. It has
 * draws of its own, so the rest of the traffic is the same with and without it.
 */
function firstTokenOf(ctx: Ctx, model: string, outputTokens: number, durationMs: number, attempt: number): number {
  const speed = SPEED[model]!;
  const waiting = speed.firstTokenMs / (speed.firstTokenMs + outputTokens * speed.msPerToken);
  const r = random(hash(ctx.seed, ctx.steps.length, attempt, 54));
  return Math.round(durationMs * Math.min(0.95, waiting * between(r, 0.75, 1.3)));
}

/** A step that contains the steps `run` adds; it fails when they end in a failure. */
function group(ctx: Ctx, kind: "chain" | "agent", name: string, run: () => boolean): boolean {
  const index = ctx.steps.length;
  const created = step(ctx, { kind, name, durationMs: 0 });
  const outer = ctx.parent;
  ctx.parent = index;
  const ok = run();
  ctx.parent = outer;
  ctx.cursor += int(ctx.r, 1, 6);
  created.durationMs = ctx.cursor - created.offsetMs;
  if (!ok) {
    created.status = "error";
    created.errorMessage = ctx.failed;
  }

  return ok;
}

function work(
  ctx: Ctx,
  kind: "tool" | "retrieval",
  name: string,
  durationMs: [number, number],
  failure?: { chance: number; message: string },
): boolean {
  const duration = Math.round(between(ctx.r, durationMs[0], durationMs[1]) * Math.exp(0.15 * normal(ctx.r)));
  const usual = failure !== undefined && ctx.r() < failure.chance ? failure.message : null;
  const message = brokenByRelease(ctx, name) ?? usual;
  if (message !== null) {
    step(ctx, { kind, name, durationMs: duration, status: "error", errorMessage: message });
    ctx.failed = message;
    return false;
  }

  step(ctx, { kind, name, durationMs: duration });
  return true;
}

type FlowName =
  | "answer_ticket"
  | "classify_intent"
  | "summarize_thread"
  | "translate_reply"
  | "refund_request"
  | "suggest_articles";

const FLOWS: readonly (readonly [FlowName, number])[] = [
  ["answer_ticket", 32],
  ["classify_intent", 24],
  ["summarize_thread", 14],
  ["suggest_articles", 12],
  ["translate_reply", 10],
  ["refund_request", 8],
];

const ROOT_KIND: Readonly<Record<FlowName, SpanKind>> = {
  answer_ticket: "agent",
  classify_intent: "chain",
  summarize_thread: "chain",
  suggest_articles: "chain",
  translate_reply: "chain",
  refund_request: "agent",
};

const FLOW_TAGS: Readonly<Record<FlowName, string[]>> = {
  answer_ticket: ["support"],
  classify_intent: ["triage"],
  summarize_thread: ["support"],
  suggest_articles: ["search"],
  translate_reply: ["i18n"],
  refund_request: ["billing"],
};

export const LANGUAGES = ["de", "fr", "es", "pl", "uk", "ja"] as const;

function runFlow(flow: FlowName, ctx: Ctx): void {
  switch (flow) {
    case "answer_ticket":
      if (!group(ctx, "chain", "retrieve_context", () => work(ctx, "retrieval", "search_help_center", [60, 260]) && work(ctx, "tool", "rerank", [25, 90]))) return;
      if (!call(ctx, "draft_answer", "claude-sonnet-5-5", [1800, 5200], [160, 620], 1)) return;
      if (ctx.r() < 0.28) {
        if (!work(ctx, "tool", "lookup_order", [80, 420], { chance: 0.03, message: "OrderServiceError: 503 Service Unavailable" })) return;
        call(ctx, "final_answer", "claude-sonnet-5-5", [2400, 6000], [120, 480], 1);
      }
      return;
    case "classify_intent":
      call(ctx, "classify", "claude-haiku-5-5", [280, 900], [4, 24]);
      return;
    case "summarize_thread":
      call(ctx, "summarize", "gpt-5-mini", [2600, 9000], [140, 420]);
      return;
    case "suggest_articles":
      if (!work(ctx, "retrieval", "vector_search", [40, 160])) return;
      call(ctx, "rank_titles", "gpt-5-nano", [500, 1300], [20, 80]);
      return;
    case "translate_reply":
      call(ctx, "translate", "gemini-2.5-flash", [300, 1400], [280, 1100]);
      return;
    case "refund_request":
      if (!call(ctx, "plan", "gpt-4.1", [900, 2200], [60, 180], 1)) return;
      if (
        !group(
          ctx,
          "chain",
          "execute_plan",
          () =>
            work(ctx, "tool", "check_order", [90, 380]) &&
            work(ctx, "tool", "issue_refund", [150, 700], { chance: 0.07, message: "RefundError: the refund window has passed (30 days)" }),
        )
      )
        return;
      call(ctx, "reply", "gpt-4.1", [1200, 2600], [90, 260], 1);
      return;
  }
}

/** One trace, from its minute, its index in that minute and its offset in the minute. */
function planTrace(minute: number, index: number, offsetMs: number, guarded: boolean): TracePlan {
  const r = random(hash(minute, index, 2));
  const flow = weighted(r, FLOWS);
  const user = Math.floor(USERS * r() ** 2.2); // a few users are far busier than the rest
  const ctx: Ctx = { r, minute, steps: [], cursor: 0, parent: 0, failed: null, guarded, seed: hash(minute, index, 3) };
  const root: Step = {
    kind: ROOT_KIND[flow],
    name: flow,
    parent: -1,
    offsetMs: 0,
    durationMs: 0,
    status: "ok",
    errorMessage: null,
    provider: null,
    model: null,
    inputTokens: null,
    outputTokens: null,
    cacheReadTokens: null,
    cacheWriteTokens: null,
    firstTokenMs: null,
    guard: null,
    prompt: null,
  };
  ctx.steps.push(root);
  const ticket = Math.floor(r() * TICKETS.length);
  const tags = [...FLOW_TAGS[flow]];
  if (flow === "answer_ticket" && r() < 0.12) {
    tags.push("beta");
  }

  const metadata: Record<string, string> = {
    plan: weighted(r, [
      ["free", 5],
      ["pro", 4],
      ["team", 2],
    ]),
    region: r() < 0.58 ? "eu" : "us",
  };
  if (flow === "translate_reply") {
    metadata.language = pick(r, LANGUAGES);
  }

  runFlow(flow, ctx);
  root.durationMs = ctx.cursor + int(r, 3, 25);
  if (ctx.failed !== null) {
    root.status = "error";
    root.errorMessage = ctx.failed;
  }

  const chat = flow === "answer_ticket" || flow === "summarize_thread" || flow === "translate_reply";
  return {
    minute,
    index,
    startMs: minute * MINUTE_MS + offsetMs,
    durationMs: root.durationMs,
    name: flow,
    userRef: userRefOf(user),
    sessionRef: chat ? sessionRefOf(user, Math.floor(minute / SESSION_MINUTES)) : null,
    tags,
    metadata,
    ticket,
    steps: ctx.steps,
  };
}

const minuteCache = new Map<number, TracePlan[]>();
const MINUTE_CACHE_SIZE = 360;

/** The traces of a minute, with or without Budget Guard acting. */
function planMinute(minute: number, guarded: boolean): TracePlan[] {
  const r = random(hash(minute, 1));
  const count = Math.min(255, poisson(r, ratePerMinute(minute)));
  const offsets = Array.from({ length: count }, () => Math.floor(r() * MINUTE_MS)).sort((a, b) => a - b);
  return offsets.map((offset, index) => planTrace(minute, index, offset, guarded));
}

/** What the model calls of a trace cost. */
function planCost(plan: TracePlan): number {
  let cost = 0;
  for (const step of plan.steps) {
    if (step.kind === "llm") {
      cost += stepCost(step);
    }
  }

  return cost;
}

/** How far a UTC day's spend has been added up, and the minute it reached the daily limit. */
interface DaySpend {
  next: number;
  spentUsd: number;
  reachedAt: number | null;
}

const daySpends = new Map<number, DaySpend>();

/**
 * Whether Budget Guard acts in this minute: the day's spend before it reached
 * the daily limit. The guard state lags spend by up to a minute, as the SDK's
 * does (the worker and the SDK each refresh every 30 seconds). A day is added
 * up a minute at a time, and only as far as it is asked about.
 */
export function guardedAt(minute: number): boolean {
  addUpSpend(minute);
  const spend = daySpends.get(Math.floor(minute / 1440))!;
  return spend.reachedAt !== null && minute > spend.reachedAt;
}

/**
 * Adds up the spend of the day of `minute` before that minute, at most
 * `limit` minutes of it at a time, and says whether it is all added up: the
 * first look at a day's afternoon would otherwise add up its whole morning in
 * one go.
 */
export function addUpSpend(minute: number, limit = Infinity): boolean {
  const day = Math.floor(minute / 1440);
  let spend = daySpends.get(day);
  if (spend === undefined) {
    if (daySpends.size >= 64) {
      daySpends.delete(daySpends.keys().next().value!);
    }

    spend = { next: day * 1440, spentUsd: 0, reachedAt: null };
    daySpends.set(day, spend);
  }

  for (let left = limit; spend.reachedAt === null && spend.next < minute && left > 0; left--) {
    for (const plan of planMinute(spend.next, false)) {
      spend.spentUsd += planCost(plan);
    }

    if (spend.spentUsd >= BUDGET_USD.daily) {
      spend.reachedAt = spend.next;
    }

    spend.next++;
  }

  return spend.reachedAt !== null || spend.next >= minute;
}

/** Every trace that starts in a minute (counted from the epoch), in start order. */
export function tracesInMinute(minute: number): TracePlan[] {
  const cached = minuteCache.get(minute);
  if (cached !== undefined) {
    return cached;
  }

  const plans = planMinute(minute, guardedAt(minute));
  if (minuteCache.size >= MINUTE_CACHE_SIZE) {
    minuteCache.delete(minuteCache.keys().next().value!);
  }

  minuteCache.set(minute, plans);
  return plans;
}

/** The trace with this id, or null if the simulator never makes it. */
export function findTrace(traceId: string): TracePlan | null {
  const decoded = decodeTraceId(traceId);
  if (decoded === null) {
    return null;
  }

  return tracesInMinute(decoded.minute)[decoded.index] ?? null;
}

// --- Content ----------------------------------------------------------------------------
// What the support assistant was asked and answered. Personal data appears as
// Privacy Shield placeholders, the way the SDK sends it.

interface Ticket {
  intent: string;
  text: string;
  answer: string;
  /** The reply a version of support_reply that asks for brevity writes: under 160 characters, and sometimes curt. */
  brief: string;
}

export const TICKETS: readonly Ticket[] = [
  {
    intent: "billing",
    text: "Hi, I was charged twice for the Pro plan this month. Could you refund one of them? My email is {email} and I paid with the card {card}.",
    answer:
      "Sorry about the double charge. I can see two payments for the Pro plan on the same day, so I have refunded the second one. It reaches your card in 5 to 7 business days.",
    brief: "I have refunded the second Pro plan payment. It reaches your card in 5 to 7 business days.",
  },
  {
    intent: "account",
    text: "I can't sign in since yesterday and the password reset email never arrives. The address on the account is {email}.",
    answer:
      "The reset emails were bouncing because your mailbox rejected our sender. I have allow-listed it and sent a new link; it is valid for one hour.",
    brief: "Your mailbox rejected our sender, so the reset emails bounced. I have allow-listed it and sent a new link, valid for one hour.",
  },
  {
    intent: "shipping",
    text: "Where is my order? It was supposed to arrive on Monday. You can reach me on {phone} if that is easier.",
    answer:
      "Your parcel left our warehouse on Friday and is with the carrier now. The latest scan says it will be delivered tomorrow before noon.",
    brief: "Your parcel is with the carrier and will be delivered tomorrow before noon.",
  },
  {
    intent: "bug",
    text: "The Export to CSV button does nothing in Firefox. Steps: open Reports, choose last month, click Export.",
    answer:
      "Thanks for the clear steps. This is a known issue with Firefox's download permissions in version 147; a fix ships on Thursday. Until then, Chrome or Safari export as expected.",
    brief: "Thanks for the steps. It is a known Firefox issue and a fix ships on Thursday; Chrome and Safari export fine until then.",
  },
  {
    intent: "plan",
    text: "Can I switch from monthly to yearly billing without losing my discount code?",
    answer:
      "Yes. When you switch to yearly billing, the discount carries over and applies to the whole year. You will get a prorated credit for the rest of this month.",
    brief: "Yes. Your discount carries over to yearly billing, and you get a prorated credit for the rest of this month.",
  },
  {
    intent: "privacy",
    text: "Please delete all the data you hold about me. The account email is {email} and my phone number is {phone}.",
    answer:
      "I have opened a deletion request for your account. Everything is erased within 30 days, and we will email you once it is complete.",
    brief: "I have opened a deletion request. Everything is erased within 30 days, and we will email you when it is done.",
  },
  {
    intent: "api",
    text: "Our webhook deliveries started failing with 401 this morning. Did something change with the signing secret? Here is the one we use: {secret}. Our invoices go to IBAN {iban}, if that helps find the account.",
    answer:
      "The signing secret was rotated after the security notice on Tuesday. Copy the new secret from Settings, Webhooks, and deliveries will succeed again; failed ones are retried for 24 hours.",
    brief: "The signing secret was rotated on Tuesday. Copy the new one from Settings, Webhooks; failed deliveries are retried for 24 hours.",
  },
  {
    intent: "refund",
    text: "I would like a refund for order {order}: the headphones stopped working after a week.",
    answer:
      "I'm sorry the headphones failed so soon. I have approved a full refund for the order and emailed you a prepaid return label.",
    brief: "Sorry the headphones failed so soon. I have approved a full refund and emailed you a prepaid return label.",
  },
];

const PLACEHOLDER_LETTERS = "abcdefghijklmnop";

/** A placeholder as Privacy Shield writes it, such as `<email:kfbnoaedlh>`: one letter per hex digit. */
function placeholder(kind: string, seed: number): string {
  const digits = (hex8(hash(seed, 1)) + hex8(hash(seed, 2))).slice(0, 10);
  return `<${kind}:${[...digits].map((digit) => PLACEHOLDER_LETTERS[Number.parseInt(digit, 16)]).join("")}>`;
}

/** The order a ticket is about, the same in the customer's text and in the tools' calls. */
function orderOf(plan: Pick<TracePlan, "minute" | "index">): string {
  return `ORD-${10_000 + (hash(plan.minute, plan.index, 7) % 89_999)}`;
}

/** The attribute that counts strings the SDK dropped because the app's redact hook raised. */
export const REDACT_FAILED = "pulse.privacy.redact_failed";

/**
 * Now and then the support app's own redact hook raises on a long thread, and
 * the SDK drops that string instead of sending it: privacy fails closed.
 */
export function redactFails(plan: Pick<TracePlan, "minute" | "index">): boolean {
  return hash(plan.minute, plan.index, 41) % 300 === 0;
}

/** The ticket text with its personal data masked, and how many values of each kind were masked. */
export function maskedTicket(plan: Pick<TracePlan, "minute" | "index" | "ticket" | "userRef">): {
  text: string;
  masked: Record<string, number>;
} {
  return mask(plan, TICKETS[plan.ticket]!.text);
}

/** What a customer wrote, with `{kind}` in place of each personal value, as the SDK sends it. */
function mask(plan: Pick<TracePlan, "minute" | "index" | "userRef">, written: string): { text: string; masked: Record<string, number> } {
  const user = Number.parseInt(plan.userRef.slice(5), 36); // the same person, the same placeholders
  const masked: Record<string, number> = {};
  const text = written.replace(/\{(\w+)\}/g, (_, kind: string) => {
    if (kind === "order") {
      return orderOf(plan);
    }

    masked[`pulse.privacy.${kind}`] = (masked[`pulse.privacy.${kind}`] ?? 0) + 1;
    return placeholder(kind, hash(user, kind.length, kind.charCodeAt(0)));
  });
  return { text, masked };
}

// --- Feedback ---------------------------------------------------------------------------
// The shop's help page has a thumbs up and a thumbs down under each answer, and
// sends the click to Pulse with the answer's trace id (docs/decisions/0051).

/** What a customer thought of an answer. */
export interface PlanFeedback {
  rating: "up" | "down";
  /** What they wrote with it, personal data masked; most write nothing. */
  comment: string | null;
  /** When they clicked, in epoch milliseconds: seconds to minutes after the answer. */
  ratedMs: number;
}

/** No customer rates an answer later than this after it. */
export const MAX_RATING_DELAY_MS = 4 * MINUTE_MS;

/** The requests whose answer a customer reads; the others help the shop's own staff. */
const RATED_FLOWS: ReadonlySet<string> = new Set<FlowName>(["answer_ticket", "refund_request"]);

/** The share of answers that get rated at all; people who got none click more often. */
const RATED_SHARE = 0.04;
const RATED_SHARE_FAILED = 0.12;

/** An answer that took longer than this annoys some of the people who waited for it. */
const SLOW_ANSWER_MS = 10_000;

interface Comments {
  up: readonly string[];
  /** About the full answer, then about the brief one. */
  down: readonly string[];
  briefDown: readonly string[];
}

const COMMENTS: Readonly<Record<string, Comments>> = {
  billing: {
    up: ["Sorted in a minute, thank you!", "Quick and clear. I expected a week of emails."],
    down: ["Fine, but why was I charged twice in the first place?", "It happened last month too. Please fix the cause."],
    briefDown: ["No word of apology for charging me twice.", "Which of the two payments? It does not say."],
  },
  account: {
    up: ["The new link worked straight away.", "Finally signed in. Thanks."],
    down: ["So it is my mailbox's fault? The reset email never came.", "The new link has not arrived either."],
    briefDown: ["Reads as if I did something wrong.", "Bounced? What does that mean for me?"],
  },
  shipping: {
    up: ["Exactly what I wanted to know.", "Good to have an exact time."],
    down: ["Tomorrow was the answer yesterday as well.", "Nobody is home tomorrow. Please call me on {phone}."],
    briefDown: ["Which carrier? That is the one thing I needed.", "No tracking number. Please call me on {phone}."],
  },
  bug: {
    up: ["Good to know it is not just me.", "Chrome works, thanks for the tip."],
    down: ["Telling me to use another browser is not a fix.", "The fix was promised for last Thursday too."],
    briefDown: ["Thursday which week?", "Our company allows Firefox only, so this does not help."],
  },
  plan: {
    up: ["That is all I needed. Switched.", "Clear answer, no small print."],
    down: ["How much is the credit? It should say.", "The page shows the full price, not my discount."],
    briefDown: ["How do I switch? It only says that I can.", "What does prorated mean?"],
  },
  privacy: {
    up: ["Straightforward, thank you.", "Good that I will get an email when it is done."],
    down: ["Why does it take 30 days?", "I asked for this last month already. My email is {email}."],
    briefDown: ["Everything? Invoices as well?", "No reference number for my request."],
  },
  api: {
    up: ["Deliveries are green again. Thanks!", "That was it, the old secret."],
    down: ["Rotating a secret without telling us broke production.", "There was no notice in our inbox about this."],
    briefDown: ["Why was it rotated? Were we affected?", "Where exactly in Settings? I had to search."],
  },
  refund: {
    up: ["Painless. The label was in my inbox at once.", "Best refund I have ever had."],
    down: ["When do I get the money back?", "I wanted a replacement, not a refund."],
    briefDown: ["When do I get the money back?", "No label in my inbox yet."],
  },
};

const FAILED_COMMENTS = ["I got an error instead of an answer.", "Nothing came back. I had to write again.", "It just stopped."];
const SLOW_COMMENTS = ["The answer is fine, but it took ages.", "I nearly gave up waiting."];

/**
 * What the customer thought of a trace's answer, or null when they did not say,
 * which is most of the time. Failed and slow answers do badly, and so do the
 * brief versions of support_reply: they come sooner, and read as curt.
 */
export function feedbackOf(plan: TracePlan): PlanFeedback | null {
  if (!RATED_FLOWS.has(plan.name)) {
    return null;
  }

  const r = random(hash(plan.minute, plan.index, 43));
  const failed = plan.steps[0]!.status === "error";
  if (r() >= (failed ? RATED_SHARE_FAILED : RATED_SHARE)) {
    return null;
  }

  const slow = plan.durationMs > SLOW_ANSWER_MS;
  const brief = plan.steps.some((step) => isBrief(step.prompt));
  const unhappy = failed ? 0.95 : 0.13 + (brief ? 0.11 : 0) + (slow ? 0.25 : 0);
  const rating = r() < unhappy ? "down" : "up";
  const written = r() < (rating === "down" ? 0.3 : 0.07);
  const comments = COMMENTS[TICKETS[plan.ticket]!.intent]!;
  const pool =
    rating === "up" ? comments.up : failed ? FAILED_COMMENTS : slow && r() < 0.6 ? SLOW_COMMENTS : brief ? comments.briefDown : comments.down;
  return {
    rating,
    comment: written ? mask(plan, pick(r, pool)).text : null,
    // Most click soon after they have read the answer.
    ratedMs: plan.startMs + plan.durationMs + int(r, 4_000, 4_000 + (MAX_RATING_DELAY_MS - 4_000) * r() ** 2),
  };
}

const SYSTEM_PROMPT =
  "You are the support assistant of an online shop. Answer in two or three short sentences, kindly and precisely. Never ask for full card numbers or passwords.";

/** What the brief versions of support_reply add to the system prompt. */
const BRIEF_RULE = "Keep every reply under 160 characters.";

const ARTICLES = [
  "Refunds and returns",
  "Changing your plan",
  "Resetting your password",
  "Tracking a delivery",
  "Exporting reports",
  "Webhooks and signing secrets",
  "Deleting your account",
  "Invoices and VAT",
];

const TRANSLATIONS: Readonly<Record<(typeof LANGUAGES)[number], string>> = {
  de: "Danke für Ihre Nachricht! Ich habe das Problem geprüft und die Rückerstattung veranlasst.",
  fr: "Merci pour votre message ! J'ai vérifié le problème et lancé le remboursement.",
  es: "¡Gracias por escribirnos! He revisado el problema y he iniciado el reembolso.",
  pl: "Dziękujemy za wiadomość! Sprawdziłem problem i zleciłem zwrot środków.",
  uk: "Дякуємо за звернення! Я перевірив проблему й оформив повернення коштів.",
  ja: "お問い合わせありがとうございます。問題を確認し、返金手続きを開始しました。",
};

export interface StepContent {
  input: unknown;
  output: unknown;
  attributes: Record<string, string | number | boolean>;
}

/** The `pulse.guard.*` attributes the SDK puts on a call Budget Guard acted on. */
function guardAttributes(step: Step): Record<string, string> {
  if (step.guard === null) {
    return {};
  }

  const attributes: Record<string, string> = {
    "pulse.guard.action": step.guard.action,
    "pulse.guard.reason": "exceeded",
    "pulse.guard.period": "day",
  };
  if (step.guard.requestedModel !== null) {
    attributes["pulse.guard.requested_model"] = step.guard.requestedModel;
  }

  return attributes;
}

/** What a step received and returned, as the SDK would have captured it. */
export function stepContent(plan: TracePlan, index: number): StepContent {
  const step = plan.steps[index]!;
  const r = random(hash(plan.minute, plan.index, 300 + index));
  const ticket = TICKETS[plan.ticket]!;
  const { text, masked } = maskedTicket(plan);
  const failed = step.status === "error";
  const query = text.length > 90 ? `${text.slice(0, 87)}...` : text;
  const documents = () =>
    Array.from({ length: int(r, 3, 5) }, (_, i) => ({
      title: ARTICLES[(plan.ticket + i * 3) % ARTICLES.length]!,
      score: Math.round((0.92 - i * 0.07 - r() * 0.04) * 100) / 100,
    }));

  switch (step.kind) {
    case "agent":
    case "chain":
      if (index > 0) {
        return step.name === "retrieve_context"
          ? { input: { query }, output: failed ? null : { documents: 3 }, attributes: {} }
          : { input: { tools: ["check_order", "issue_refund"] }, output: failed ? null : { done: true }, attributes: {} };
      }

      return {
        input: { ticket: text },
        output: failed ? null : { status: "answered" },
        attributes: { ...masked, "app.version": `2.14.${hash(plan.minute, 9) % 6}` },
      };
    case "retrieval":
      return {
        input: { query },
        output: { documents: documents() },
        attributes: { index: step.name === "vector_search" ? "articles-v3" : "help-center", "documents.requested": 8 },
      };
    case "tool":
      if (step.name === "rerank") {
        return { input: { query, candidates: 8 }, output: { kept: 3 }, attributes: {} };
      }

      if (step.name === "issue_refund") {
        return {
          input: { order_id: orderOf(plan), reason: ticket.intent },
          output: failed ? null : { refund_id: `rf_${hash(plan.minute, plan.index).toString(36)}`, status: "pending" },
          attributes: {},
        };
      }

      return {
        input: { order_id: orderOf(plan) },
        output: failed ? null : { status: "in_transit", carrier: "parcel-post", eta_days: int(r, 1, 3) },
        attributes: {},
      };
    case "llm": {
      const attributes: Record<string, string | number | boolean> = {
        temperature: step.name === "classify" ? 0 : 0.3,
        ...guardAttributes(step),
        ...cacheAttributes(step),
        ...promptAttributes(step),
        ...firstTokenAttributes(step),
      };
      if (failed) {
        return { input: { messages: [{ role: "user", content: text }] }, output: null, attributes };
      }

      if (step.name === "classify") {
        return {
          input: {
            messages: [
              { role: "system", content: "Classify the ticket as one of: billing, account, shipping, bug, plan, privacy, api, refund." },
              { role: "user", content: text },
            ],
          },
          output: { content: JSON.stringify({ intent: ticket.intent, confidence: Math.round((0.86 + r() * 0.13) * 100) / 100 }) },
          attributes: { ...attributes, ...masked },
        };
      }

      if (step.name === "summarize") {
        const dropped = redactFails(plan);
        return {
          input: {
            messages: [
              { role: "system", content: "Summarise the support thread in three bullet points for the next agent." },
              { role: "user", content: dropped ? "<redact failed>" : `${text}\n\nAgent: ${ticket.answer}\n\nCustomer: Thanks, that helps.` },
            ],
          },
          output: { content: `- Customer asked about ${ticket.intent}.\n- ${ticket.answer.split(". ")[0]}.\n- Resolved; no follow-up needed.` },
          attributes: dropped ? { ...attributes, ...masked, [REDACT_FAILED]: 1 } : { ...attributes, ...masked },
        };
      }

      if (step.name === "translate") {
        const language = (plan.metadata.language ?? "de") as (typeof LANGUAGES)[number];
        return {
          input: { messages: [{ role: "system", content: `Translate the reply into ${language}.` }, { role: "user", content: ticket.answer }] },
          output: { content: TRANSLATIONS[language] },
          attributes,
        };
      }

      if (step.name === "rank_titles") {
        return {
          input: { messages: [{ role: "user", content: `Pick the three most useful articles for: ${query}` }] },
          output: { content: documents().slice(0, 3).map((document) => document.title).join("\n") },
          attributes,
        };
      }

      if (step.name === "plan") {
        return {
          input: { messages: [{ role: "system", content: "Decide which tools to call to resolve the refund." }, { role: "user", content: text }] },
          output: { tool_calls: [{ name: "check_order" }, { name: "issue_refund" }] },
          attributes: { ...attributes, ...masked },
        };
      }

      const brief = isBrief(step.prompt);
      return {
        input: { messages: [{ role: "system", content: brief ? `${SYSTEM_PROMPT} ${BRIEF_RULE}` : SYSTEM_PROMPT }, { role: "user", content: text }] },
        output: { role: "assistant", content: brief ? ticket.brief : ticket.answer },
        attributes: { ...attributes, ...masked },
      };
    }
  }
}

/** Masked counts per ticket: they depend on the ticket's wording only, not on the customer. */
const ticketMasks = new Map<number, Readonly<Record<string, number>>>();

/**
 * The `pulse.privacy.*` counts a step's span carries, as in `stepContent`, without
 * building the content: the Privacy Shield page adds them up over whole weeks.
 */
export function maskedCounts(plan: TracePlan, index: number): Readonly<Record<string, number>> {
  const step = plan.steps[index]!;
  const carries =
    step.kind === "agent" || step.kind === "chain"
      ? index === 0
      : step.kind === "llm" && step.status !== "error" && step.name !== "translate" && step.name !== "rank_titles";
  if (!carries) {
    return {};
  }

  let masked = ticketMasks.get(plan.ticket);
  if (masked === undefined) {
    masked = maskedTicket(plan).masked;
    ticketMasks.set(plan.ticket, masked);
  }

  return step.kind === "llm" && step.name === "summarize" && redactFails(plan) ? { ...masked, [REDACT_FAILED]: 1 } : masked;
}

// --- Ingest ----------------------------------------------------------------------------

/** A span as `POST /v1/spans` takes it (docs/api/ingest.md). */
export interface IngestSpan {
  traceId: string;
  spanId: string;
  parentSpanId?: string;
  kind: SpanKind;
  name: string;
  startedAt: string;
  endedAt: string;
  status: SpanStatus;
  errorMessage?: string;
  provider?: string;
  model?: string;
  inputTokens?: number;
  outputTokens?: number;
  input?: unknown;
  output?: unknown;
  attributes?: Record<string, string | number | boolean>;
  trace?: { name: string; userRef: string; sessionRef?: string; tags: string[]; metadata: Record<string, string> };
}

/** The prompt a call was made with, under the OpenTelemetry names the SDKs send (docs/decisions/0048). */
export function promptAttributes(step: Step): Record<string, string> {
  if (step.prompt === null) {
    return {};
  }

  return step.prompt.version === null
    ? { "gen_ai.prompt.name": step.prompt.name }
    : { "gen_ai.prompt.name": step.prompt.name, "gen_ai.prompt.version": step.prompt.version };
}

/** The prompt-cache counts of a call, under the names the SDKs send (docs/decisions/0042). */
export function cacheAttributes(step: Step): Record<string, number> {
  if (step.cacheReadTokens === null && step.cacheWriteTokens === null) {
    return {};
  }

  return {
    "gen_ai.usage.cache_read.input_tokens": step.cacheReadTokens ?? 0,
    "gen_ai.usage.cache_creation.input_tokens": step.cacheWriteTokens ?? 0,
  };
}

/** When a streamed call's first token arrived, under the name the SDKs send (docs/decisions/0054). */
export function firstTokenAttributes(step: Step): Record<string, number> {
  return step.firstTokenMs === null ? {} : { "pulse.time_to_first_token_ms": step.firstTokenMs };
}

/** Every span of a trace, ready to send, content included. */
export function ingestSpans(plan: TracePlan): IngestSpan[] {
  const traceId = traceIdOf(plan);
  return plan.steps.map((step, index) => {
    const content = stepContent(plan, index);
    const span: IngestSpan = {
      traceId,
      spanId: spanIdOf(plan, index),
      kind: step.kind,
      name: step.name,
      startedAt: new Date(plan.startMs + step.offsetMs).toISOString(),
      endedAt: new Date(plan.startMs + step.offsetMs + step.durationMs).toISOString(),
      status: step.status,
    };
    if (step.parent >= 0) span.parentSpanId = spanIdOf(plan, step.parent);
    if (step.errorMessage !== null) span.errorMessage = step.errorMessage;
    if (step.provider !== null) span.provider = step.provider;
    if (step.model !== null) span.model = step.model;
    if (step.inputTokens !== null) span.inputTokens = step.inputTokens;
    if (step.outputTokens !== null) span.outputTokens = step.outputTokens;
    if (content.input !== null) span.input = content.input;
    if (content.output !== null) span.output = content.output;
    if (Object.keys(content.attributes).length > 0) span.attributes = content.attributes;
    if (index === 0) {
      span.trace = { name: plan.name, userRef: plan.userRef, tags: plan.tags, metadata: plan.metadata };
      if (plan.sessionRef !== null) span.trace.sessionRef = plan.sessionRef;
    }

    return span;
  });
}
