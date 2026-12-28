/** Creating spans, keeping the current one in context, and handing finished spans to the exporter. */

import { AsyncLocalStorage } from "node:async_hooks";
import type { Guard } from "./guard.js";
import { newSpanId, newTraceId } from "./ids.js";
import { log } from "./log.js";
import type { Masker } from "./privacy.js";
import { currentPrompt, NAME_ATTRIBUTE, VERSION_ATTRIBUTE } from "./prompt.js";
import { shared } from "./shared.js";
import { Span, type SpanKind, type TraceInfo, type WireSpan } from "./span.js";

/** Receives finished spans. */
export interface SpanSink {
  enqueue(span: WireSpan): void;
}

const storage = shared("span", () => new AsyncLocalStorage<Span>());

// The API accepts spans that started within the last 7 days; an hour of margin covers clock skew.
const MAX_AGE_MS = (7 * 24 - 1) * 60 * 60 * 1000;

const frameworks = shared("frameworks", () => new Map<string, () => Span | undefined>());

/** The span active in the current async context, if any. */
export function currentSpan(): Span | undefined {
  return [...frameworks.values()].reduce<Span | undefined>((span, find) => innermost(span, find()), storage.getStore());
}

/**
 * Registers a framework that keeps the running step in a context of its own (see
 * `langchain.ts`), so that spans the application starts inside a step nest under it.
 */
export function follow(framework: string, find: () => Span | undefined): void {
  frameworks.set(framework, find);
}

/** Of two spans running around the same code, the one that started last is inside the other. */
export function innermost(one: Span | undefined, other: Span | undefined): Span | undefined {
  if (one === undefined || other === undefined) {
    return one ?? other;
  }

  return one.order > other.order ? one : other;
}

/** Runs `fn` with `span` as the current one. Starting and finishing it stays with the caller. */
export function runWithin<T>(span: Span, fn: () => T): T {
  return storage.run(span, fn);
}

/** Starts and finishes spans for one configuration. */
export class Tracer {
  constructor(
    private readonly sink: SpanSink | null,
    private readonly options: { sampleRate: number; captureContent: boolean; privacy: Masker | null; guard?: Guard | null },
  ) {}

  /** Budget Guard, when Pulse is configured to send and the guard is on. */
  get guard(): Guard | null {
    return this.options.guard ?? null;
  }

  /** Whether finished spans go anywhere; integrations skip capture work when they do not. */
  get recording(): boolean {
    return this.sink !== null;
  }

  /** Starts a span under `parent`: by default the one the caller is running in. */
  start(name: string, kind: SpanKind, trace: TraceInfo | null, parent: Span | undefined = currentSpan()): Span {
    let traceId: string;
    let parentId: string | null;
    let sampled: boolean;
    let info = trace;
    if (parent === undefined) {
      traceId = newTraceId();
      parentId = null;
      // Sampling is decided once per trace, so a trace is always complete or absent.
      sampled = this.options.sampleRate >= 1 || Math.random() < this.options.sampleRate;
    } else {
      traceId = parent.traceId;
      parentId = parent.spanId;
      sampled = parent.sampled;
      info = null; // trace-level fields belong to the root span only
    }

    const span = new Span(
      traceId,
      newSpanId(),
      parentId,
      kind,
      name,
      Date.now(),
      sampled,
      // Content is only captured (copied and masked) when the span will be sent.
      this.options.captureContent && sampled && this.sink !== null,
      info,
      this.options.privacy,
    );
    // Only model calls say which prompt they ran with, so a trace shows which call used it.
    const prompt = kind === "llm" ? currentPrompt() : undefined;
    if (prompt !== undefined) {
      span.attributes[NAME_ATTRIBUTE] = prompt.name;
      if (prompt.version !== undefined) {
        span.attributes[VERSION_ATTRIBUTE] = prompt.version;
      }
    }

    if (span.sampled && this.sink !== null) {
      span.maskTrace();
    }

    return span;
  }

  finish(span: Span): void {
    span.end();
    if (!span.sampled || this.sink === null) {
      return;
    }

    if (Date.now() - span.startedAt > MAX_AGE_MS) {
      log.warn(`span "${span.name}" started more than 7 days ago; the API would reject it`);
      return;
    }

    this.sink.enqueue(span.toWire());
  }
}

function isThenable(value: unknown): value is PromiseLike<unknown> {
  return (typeof value === "object" || typeof value === "function") && value !== null && typeof (value as { then?: unknown }).then === "function";
}

/** A span that records into nothing, used when the SDK itself failed. */
function detachedSpan(name: string, kind: SpanKind): Span {
  return new Span("0".repeat(32), "0".repeat(16), null, kind, name, Date.now(), false, false);
}

/**
 * Runs `fn` inside a new span, which is current for everything `fn` does, across
 * `await`. The span ends when `fn` returns or, if it returns a promise, when the
 * promise settles; an error marks it failed and is passed on unchanged.
 */
export function runInSpan<T>(tracer: () => Tracer, name: string, kind: SpanKind, trace: TraceInfo | null, fn: (span: Span) => T): T {
  let span: Span;
  let attached = true;
  try {
    span = tracer().start(name, kind, trace);
  } catch (error) {
    log.warn(`could not start span "${name}"`, error);
    span = detachedSpan(name, kind);
    attached = false;
  }

  const finish = (failed: boolean, error?: unknown) => {
    try {
      if (failed) {
        span.recordError(error);
      }

      if (attached) {
        tracer().finish(span);
      }
    } catch (failure) {
      log.warn(`could not finish span "${name}"`, failure);
    }
  };

  let result: T;
  try {
    result = attached ? storage.run(span, fn, span) : fn(span);
  } catch (error) {
    finish(true, error);
    throw error;
  }

  if (isThenable(result)) {
    return result.then(
      (value) => {
        finish(false);
        return value;
      },
      (error: unknown) => {
        finish(true, error);
        throw error;
      },
    ) as T;
  }

  finish(false);
  return result;
}
