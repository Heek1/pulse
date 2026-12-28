/** A span: one step of a trace, in the shape of the ingest contract (docs/api/ingest.md). */

import type { Masker } from "./privacy.js";
import { shared } from "./shared.js";
import * as wire from "./wire.js";
import type { Json } from "./wire.js";

export type SpanKind = "llm" | "tool" | "retrieval" | "chain" | "agent";
export const KINDS: ReadonlySet<string> = new Set<SpanKind>(["llm", "tool", "retrieval", "chain", "agent"]);

export type AttributeValue = string | number | boolean | null;

/** Fields that describe the whole trace; sent with its root span. */
export interface TraceInfo {
  name?: string | undefined;
  userRef?: string | undefined;
  sessionRef?: string | undefined;
  tags?: readonly string[] | undefined;
  metadata?: Readonly<Record<string, unknown>> | undefined;
}

/** A span as the ingest API takes it. */
export interface WireSpan {
  traceId: string;
  spanId: string;
  parentSpanId?: string;
  kind: SpanKind;
  name: string;
  startedAt: string;
  endedAt: string;
  status: "ok" | "error";
  errorMessage?: string;
  provider?: string;
  model?: string;
  inputTokens?: number;
  outputTokens?: number;
  input?: Json;
  output?: Json;
  attributes?: Record<string, AttributeValue>;
  trace?: { name?: string; userRef?: string; sessionRef?: string; tags?: string[]; metadata?: Record<string, Json> };
}

const MAX_ERROR_MESSAGE = 4096;
const MAX_DURATION_MS = 24 * 60 * 60 * 1000;

const count = shared("count", () => ({ started: 0 }));

/** A unit of work. Get one from `span(...)` or `trace(...)`; do not construct it yourself. */
export class Span {
  endedAt: number | null = null;
  status: "ok" | "error" = "ok";
  errorMessage: string | null = null;
  provider: string | null = null;
  model: string | null = null;
  inputTokens: number | null = null;
  outputTokens: number | null = null;
  input: Json = null;
  output: Json = null;
  readonly attributes: Record<string, unknown> = {};
  /** Spans in the order they started, which a clock cannot always tell. Not sent. */
  readonly order: number = count.started++;

  constructor(
    readonly traceId: string,
    readonly spanId: string,
    readonly parentSpanId: string | null,
    public kind: SpanKind,
    public name: string,
    readonly startedAt: number,
    /** Whether the trace was sampled; unsampled spans are timed but never sent. */
    readonly sampled: boolean,
    /** Whether `setInput`/`setOutput` copy content; false when it would go nowhere. */
    readonly captureContent: boolean,
    public trace: TraceInfo | null = null,
    private readonly privacy: Masker | null = null,
  ) {}

  /** Attaches a small value; text is masked by Privacy Shield like captured content. */
  setAttribute(key: string, value: AttributeValue): void {
    this.attributes[key] = typeof value === "string" && this.privacy !== null ? this.privacy.mask(value, this.attributes) : value;
  }

  /** Marks the span as a call to `model` at `provider`; used for pricing. */
  setModel(provider: string, model: string): void {
    this.provider = provider.toLowerCase();
    this.model = model;
  }

  /** Records the token counts the provider reported. */
  setUsage(inputTokens: number | null, outputTokens: number | null): void {
    this.inputTokens = inputTokens;
    this.outputTokens = outputTokens;
  }

  /**
   * Records the prompt or arguments, unless content capture is off. A copy is
   * taken now, so later changes to `value` are not recorded; above 32 KiB only a
   * preview is kept.
   */
  setInput(value: unknown): void {
    if (this.captureContent) {
      this.input = wire.content(value, this.privacy, this.attributes);
    }
  }

  /** Records the completion or result, unless content capture is off (copied like `setInput`). */
  setOutput(value: unknown): void {
    if (this.captureContent) {
      this.output = wire.content(value, this.privacy, this.attributes);
    }
  }

  /** Marks the span as failed. The message is masked: errors often quote the input. */
  recordError(error: unknown): void {
    this.status = "error";
    let message = typeof error === "string" ? error : error instanceof Error ? `${error.name}: ${error.message}` : String(error);
    if (this.privacy !== null) {
      message = this.privacy.mask(message, this.attributes);
    }

    this.errorMessage = wire.cut(message, MAX_ERROR_MESSAGE);
  }

  /** Masks the trace-level fields a root span carries (user and session references, tags, metadata). */
  maskTrace(): void {
    const info = this.trace;
    const masker = this.privacy;
    if (info === null || masker === null) {
      return;
    }

    const counts = this.attributes;
    this.trace = {
      name: info.name,
      userRef: info.userRef ? masker.mask(info.userRef, counts) : info.userRef,
      sessionRef: info.sessionRef ? masker.mask(info.sessionRef, counts) : info.sessionRef,
      tags: (info.tags ?? []).map((tag) => masker.mask(String(tag), counts)),
      metadata: masker.maskTree(wire.toJson(info.metadata ?? {}) ?? {}, counts) as Record<string, unknown>,
    };
  }

  /** Stamps the end time (only the first call counts). */
  end(): void {
    this.endedAt ??= Date.now();
  }

  /**
   * The span as the ingest API expects it. Values the API would reject are
   * cleaned or dropped here, because one invalid span makes the API reject its
   * whole batch.
   */
  toWire(): WireSpan {
    const ended = Math.min(Math.max(this.endedAt ?? Date.now(), this.startedAt), this.startedAt + MAX_DURATION_MS);
    const span: WireSpan = {
      traceId: this.traceId,
      spanId: this.spanId,
      kind: this.kind,
      name: wire.text(this.name, 256) ?? "span",
      startedAt: new Date(this.startedAt).toISOString(),
      endedAt: new Date(ended).toISOString(),
      status: this.status,
    };
    const optional: { [K in keyof WireSpan]?: WireSpan[K] | undefined } = {
      parentSpanId: this.parentSpanId ?? undefined,
      errorMessage: this.errorMessage ?? undefined,
      provider: wire.token(this.provider, 64),
      model: wire.token(this.model, 128),
      inputTokens: wire.tokenCount(this.inputTokens),
      outputTokens: wire.tokenCount(this.outputTokens),
      input: this.input ?? undefined,
      output: this.output ?? undefined,
      attributes: wire.attributes(this.attributes),
    };
    for (const [key, value] of Object.entries(optional)) {
      if (value !== undefined) {
        (span as unknown as Record<string, unknown>)[key] = value;
      }
    }

    if (this.trace !== null) {
      const trace = {
        name: wire.text(this.trace.name, 256),
        userRef: wire.text(this.trace.userRef, 256),
        sessionRef: wire.text(this.trace.sessionRef, 256),
        tags: wire.tags(this.trace.tags ?? []),
        metadata: wire.metadata(this.trace.metadata ?? {}),
      };
      span.trace = Object.fromEntries(Object.entries(trace).filter(([, value]) => value !== undefined));
    }

    return span;
  }
}
