/**
 * Pulse: observability for LLM applications.
 *
 *     import * as pulse from "pulse-llm";
 *     import OpenAI from "openai";
 *
 *     pulse.init({ apiKey: "pk_..." });         // or set PULSE_API_KEY
 *     const openai = pulse.wrap(new OpenAI());  // also Anthropic and Google Gen AI clients
 *
 *     await pulse.trace({ name: "answer_ticket", userRef: "user-42" }, async () => {
 *       const docs = await pulse.span({ name: "search", kind: "retrieval" }, () => search(question));
 *       return pulse.prompt({ name: "answer_ticket", version: "4" }, () =>
 *         openai.chat.completions.create({ model: "gpt-5", messages: [...] }),
 *       );
 *     });
 *
 *     pulse.feedback(traceId, "up");            // what the user thought of the answer
 *
 * Until `init` is called with an API key every span is a no-op, so instrumented
 * code runs unchanged in tests and local scripts. Nothing in this package throws
 * into your application because Pulse is down or misconfigured.
 */

import { Client } from "./client.js";
import { isSendableApiKey, type PulseOptions, resolveConfig } from "./config.js";
import type { FeedbackRating } from "./feedback.js";
import { BudgetExceeded } from "./guard.js";
import { log, setLogger } from "./log.js";
import { makePrompt, runInPrompt } from "./prompt.js";
import { SHAPES } from "./providers.js";
import { KINDS, type Span, type SpanKind, type TraceInfo } from "./span.js";
import { currentSpan, runInSpan } from "./tracer.js";
import { VERSION } from "./version.js";
import { wrap as wrapClient } from "./wrap.js";

export type { Logger } from "./log.js";
export type { PulseOptions } from "./config.js";
export type { Detector, PrivacyShieldOptions } from "./privacy.js";
export type { FeedbackRating } from "./feedback.js";
export type { BudgetExceededDetails } from "./guard.js";
export type { PromptRef } from "./prompt.js";
export type { AttributeValue, Span, SpanKind } from "./span.js";
export { BudgetExceeded, Client, currentSpan, VERSION };

export interface SpanOptions {
  /** Shown in the waterfall; defaults to the function's name. */
  name?: string;
  /** What the step does: chain (default), llm, tool, retrieval or agent. */
  kind?: SpanKind;
}

export interface TraceOptions extends SpanOptions {
  /** Your reference for the end user, such as an id; never an email (Privacy Shield would mask it anyway). */
  userRef?: string;
  /** Groups traces of one conversation or session. */
  sessionRef?: string;
  /** Up to 20 labels to filter by. */
  tags?: Iterable<string>;
  /** Small JSON values to filter and group by. */
  metadata?: Readonly<Record<string, unknown>>;
}

let active = new Client(resolveConfig({ enabled: false }, {}));
let exitHook = false;

/**
 * Configures Pulse for this process. Options override `PULSE_*` environment
 * variables. Calling `init` again replaces the previous configuration.
 *
 * Privacy Shield is on by default: emails, phone numbers, IBANs, card numbers,
 * API keys and JWTs in captured content are replaced by stable placeholders
 * before they leave the process. Pass `privacy: { ... }` to tune it, or `false`.
 *
 * Budget Guard is on too: the project's budget state is fetched in the
 * background, and once a budget is used up its policy applies to wrapped calls
 * (warn, switch to a cheaper model, or reject with `BudgetExceeded`). If Pulse
 * cannot be reached, calls run as usual unless `guardOnError: "closed"`.
 * `guard: false` turns it off.
 *
 * Throws a `RangeError` if an option cannot work, such as a sample rate above 1.
 */
export function init(options: PulseOptions = {}): Client {
  const config = resolveConfig(options);
  setLogger(options.logger);
  const previous = active;
  active = new Client(config);
  void previous.shutdown();
  if (config.enabled && config.apiKey === undefined) {
    log.warn("no API key (set PULSE_API_KEY); spans will not be sent");
  } else if (config.enabled && config.apiKey !== undefined && !isSendableApiKey(config.apiKey)) {
    // Never log the key itself: it is a secret.
    log.warn(
      "the API key contains spaces or invisible characters, often left by copying and pasting; copy it again. Spans will not be sent",
    );
  }

  if (!exitHook) {
    exitHook = true;
    // Sends what is queued when the event loop runs dry. Call shutdown() yourself
    // before process.exit() or on a signal: neither fires this event.
    process.once("beforeExit", () => void active.shutdown());
  }

  return active;
}

function checkKind(kind: SpanKind): SpanKind {
  if (!KINDS.has(kind)) {
    throw new RangeError(`unknown span kind "${String(kind)}"; choose from ${[...KINDS].join(", ")}`);
  }

  return kind;
}

/**
 * Runs `fn` as a trace: a root span that every span started inside it, across
 * `await`, belongs to. Returns what `fn` returns; a promise is passed through, and
 * the span ends when it settles. Inside another trace this starts a child span.
 */
export function trace<T>(nameOrOptions: string | TraceOptions, fn: (span: Span) => T): T {
  const options: TraceOptions = typeof nameOrOptions === "string" ? { name: nameOrOptions } : nameOrOptions;
  const name = options.name ?? (fn.name || "trace");
  const info: TraceInfo = {
    name,
    userRef: options.userRef,
    sessionRef: options.sessionRef,
    tags: [...(options.tags ?? [])],
    metadata: { ...options.metadata },
  };
  return runInSpan(() => active.tracer, name, checkKind(options.kind ?? "chain"), info, fn);
}

export interface PromptOptions {
  /** The template's name, such as `answer_ticket`: 1 to 128 characters. */
  name: string;
  /** Its version, such as `"4"`, `"2026-12-18"` or `"prod"`: up to 64 characters, or a whole number. */
  version?: string | number;
}

/**
 * Runs `fn` with a prompt: the model calls made inside it, across `await`, record
 * that they ran with prompt `name` at `version`, and the dashboard compares the
 * versions of a prompt by cost, latency, errors and eval pass rates. Returns what
 * `fn` returns.
 *
 * Both are labels from your code, stored as sent: never put users' data in them,
 * and do not make the version change on every call. Only `llm` spans get them; the
 * innermost block wins. A label outside the limits is left out with a warning
 * instead of throwing.
 */
export function prompt<T>(nameOrOptions: string | PromptOptions, fn: () => T): T {
  const options: PromptOptions = typeof nameOrOptions === "string" ? { name: nameOrOptions } : nameOrOptions;
  return runInPrompt(makePrompt(options.name, options.version), fn);
}

/** Runs `fn` as one step of the current trace (or starts a trace if there is none). */
export function span<T>(nameOrOptions: string | SpanOptions, fn: (span: Span) => T): T {
  const options: SpanOptions = typeof nameOrOptions === "string" ? { name: nameOrOptions } : nameOrOptions;
  const name = options.name ?? (fn.name || "span");
  return runInSpan(() => active.tracer, name, checkKind(options.kind ?? "chain"), null, fn);
}

/**
 * Records every model call made through `client` as an `llm` span: model, token
 * counts, latency, time to first token for streams, and (with content capture on)
 * the prompt and the answer. Supports OpenAI (chat completions, responses,
 * embeddings), Anthropic (messages) and Google Gen AI (`models.generateContent`
 * and `generateContentStream`) clients, streamed or not, plus clients with the
 * same API layout (pass `provider`).
 *
 * The returned object behaves like `client`. A client Pulse does not recognise is
 * returned unchanged. `wrap` can be called before `init`. Budget Guard applies to
 * the calls made through it: with the `block` policy a call rejects with
 * `BudgetExceeded` before the provider is called.
 */
export function wrap<T>(client: T, options: { provider?: string } = {}): T {
  return wrapClient(client, () => active.tracer, SHAPES, options.provider);
}

/**
 * The id of the trace that is running, to hand out with its answer so that `feedback`
 * can say later what the user thought of it. `undefined` outside a trace, and when the
 * trace is not recorded: Pulse is off, or sampling left it out.
 */
export function currentTraceId(): string | undefined {
  const current = currentSpan();
  return current?.sampled && active.tracer.recording ? current.traceId : undefined;
}

export interface FeedbackOptions {
  /** What the person wrote, up to 2,000 characters. */
  comment?: string;
}

/**
 * Tells Pulse what a person thought of an answer: `"up"` or `"down"`, with an optional
 * comment. A trace has one feedback, so sending another replaces it, and `"none"` takes
 * it back.
 *
 * `traceId` is what `currentTraceId()` returned while the answer was made; it can have
 * been to the user's browser and back, and `undefined` does nothing. Call this on your
 * server, never with an API key in a page or an app.
 *
 * The comment is masked by Privacy Shield, cut to 2,000 characters, and left out when
 * content capture is off. Sending happens in the background, like spans: this returns
 * at once, and a value Pulse cannot use is a warning in the log, never an exception.
 */
export function feedback(traceId: string | undefined, rating: FeedbackRating, options?: FeedbackOptions): void {
  active.feedback(traceId, rating, options);
}

/** Sends queued spans and feedback now; resolves to false if the timeout expired first. */
export function flush(timeoutMs?: number): Promise<boolean> {
  return active.flush(timeoutMs);
}

/** Flushes and stops sending. Call it before `process.exit()`. */
export function shutdown(timeoutMs?: number): Promise<void> {
  return active.shutdown(timeoutMs);
}
