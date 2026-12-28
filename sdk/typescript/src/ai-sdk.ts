/**
 * The Vercel AI SDK, version 7 and later: every `generateText`, `streamText` and
 * embedding is recorded, with its model calls and tools.
 *
 *     import { registerTelemetry } from "ai";
 *     import { pulseTelemetry } from "pulse-llm/ai-sdk";
 *
 *     pulse.init({ apiKey: "pk_..." });
 *     registerTelemetry(pulseTelemetry());
 *
 *     await generateText({ model, prompt, tools, telemetry: { functionId: "answer_ticket" } });
 *
 * Prompts and answers go through Privacy Shield like those of a wrapped client, and
 * the AI SDK's `recordInputs` and `recordOutputs` are respected. A call made inside
 * `pulse.trace` joins that trace, and what a tool does is nested under the tool.
 */

import { activeTracer } from "./active.js";
import { first, identify, PARAMETERS, Running, safely, SESSION_KEYS, USER_KEYS } from "./frameworks.js";
import { cache, dropUndefined, get, int, items, message, parameters, set, str } from "./providers.js";
import { shared } from "./shared.js";
import type { Span, SpanKind, TraceInfo } from "./span.js";
import { currentSpan, runWithin } from "./tracer.js";

type Event = Readonly<Record<string, unknown>>;

/** The parts of the AI SDK's `Telemetry` interface that Pulse implements. */
export interface PulseTelemetry {
  onStart(event: unknown): void;
  onLanguageModelCallStart(event: unknown): void;
  onLanguageModelCallEnd(event: unknown): void;
  onObjectStepStart(event: unknown): void;
  onObjectStepEnd(event: unknown): void;
  onEmbedStart(event: unknown): void;
  onEmbedEnd(event: unknown): void;
  onToolExecutionStart(event: unknown): void;
  onToolExecutionEnd(event: unknown): void;
  onStepError(event: unknown): void;
  onEnd(event: unknown): void;
  onAbort(event: unknown): void;
  onError(event: unknown): void;
  executeLanguageModelCall<T>(options: { callId: string; execute: () => PromiseLike<T> }): PromiseLike<T>;
  executeTool<T>(options: { callId: string; toolCallId: string; execute: () => PromiseLike<T> }): PromiseLike<T>;
}

/** One call of an AI SDK function. */
interface Operation {
  /** Missing for `embed`, which is a single model call. */
  root: Span | undefined;
  parent: Span | undefined;
  info: TraceInfo;
  /** The model call, tools and embeddings running inside it. */
  open: Map<string, Span>;
}

const MODEL_CALL = "model";
const GENERATES = new Set(["ai.generateText", "ai.streamText", "ai.generateObject", "ai.streamObject"]);

const operations = shared("ai-sdk", () => new Running<Operation>());

export function pulseTelemetry(): PulseTelemetry {
  return {
    onStart: (event) => safely("the AI SDK", () => start(event as Event)),
    onLanguageModelCallStart: (event) => safely("the AI SDK", () => startCall(event as Event)),
    onLanguageModelCallEnd: (event) => safely("the AI SDK", () => endCall(event as Event)),
    onObjectStepStart: (event) => safely("the AI SDK", () => startCall(event as Event)),
    onObjectStepEnd: (event) => safely("the AI SDK", () => endCall(event as Event)),
    onEmbedStart: (event) => safely("the AI SDK", () => startEmbedding(event as Event)),
    onEmbedEnd: (event) => safely("the AI SDK", () => endEmbedding(event as Event)),
    onToolExecutionStart: (event) => safely("the AI SDK", () => startTool(event as Event)),
    onToolExecutionEnd: (event) => safely("the AI SDK", () => endTool(event as Event)),
    onStepError: (event) => safely("the AI SDK", () => close(event as Event, false)),
    onEnd: (event) => safely("the AI SDK", () => end(event as Event)),
    onAbort: (event) => safely("the AI SDK", () => close(event as Event, true)),
    onError: (event) => safely("the AI SDK", () => close(event as Event, true)),
    executeLanguageModelCall: ({ callId, execute }) => within(callId, MODEL_CALL, execute),
    executeTool: ({ callId, toolCallId, execute }) => within(callId, `tool:${toolCallId}`, execute),
  };
}

function within<T>(callId: string, key: string, execute: () => PromiseLike<T>): PromiseLike<T> {
  const span = operations.get(callId)?.open.get(key);
  return span === undefined ? execute() : runWithin(span, execute);
}

const operationOf = (event: Event): Operation | undefined => operations.get(String(event.callId));

function start(event: Event): void {
  const callId = String(event.callId);
  if (operations.get(callId) !== undefined) {
    return; // registered twice
  }

  const id = String(event.operationId);
  const name = str(event.functionId) ?? id.replace(/^ai\./, "");
  const context = get(event, "runtimeContext") as Record<string, unknown> | undefined;
  const info: TraceInfo = { name, userRef: first(context, USER_KEYS), sessionRef: first(context, SESSION_KEYS) };
  const parent = currentSpan();
  let root: Span | undefined;
  if (id !== "ai.embed") {
    const kind: SpanKind = GENERATES.has(id) ? "agent" : id === "ai.rerank" ? "retrieval" : "chain";
    root = activeTracer().start(name, kind, info, parent);
    set(root, "gen_ai.request.model", event.modelId);
    if (event.recordInputs !== false) {
      root.setInput(event.value ?? dropUndefined({ prompt: event.prompt, messages: event.messages, query: event.query, documents: event.documents, text: event.text }));
    }
  }

  operations.add(callId, { root, parent, info, open: new Map() });
}

function open(operation: Operation, key: string, name: string, kind: SpanKind): Span | undefined {
  if (operation.open.has(key)) {
    return undefined; // registered twice
  }

  const span = activeTracer().start(name, kind, operation.info, operation.root ?? operation.parent);
  operation.open.set(key, span);
  return span;
}

function take(event: Event, key: string): Span | undefined {
  const operation = operationOf(event);
  const span = operation?.open.get(key);
  operation?.open.delete(key);
  return span;
}

// -- model calls ---------------------------------------------------------------------------------

function startCall(event: Event): void {
  const operation = operationOf(event);
  const span = operation && open(operation, MODEL_CALL, `chat ${String(event.modelId)}`, "llm");
  if (span === undefined) {
    return;
  }

  identify(span, event.provider, event.modelId);
  parameters(span, event, PARAMETERS);
  if (event.recordInputs !== false) {
    span.setInput({ messages: [...instructions(event.instructions), ...items(event.promptMessages ?? event.messages)] });
  }
}

function endCall(event: Event): void {
  const span = take(event, MODEL_CALL);
  if (span === undefined) {
    return;
  }

  identify(span, event.provider, get(event, "response", "modelId") ?? event.modelId);
  set(span, "gen_ai.response.id", event.responseId ?? get(event, "response", "id"));
  set(span, "gen_ai.response.finish_reasons", event.finishReason);
  usage(span, event.usage);
  const firstOutput = get(event, "performance", "timeToFirstOutputMs");
  if (typeof firstOutput === "number") {
    span.setAttribute("pulse.stream", true);
    span.setAttribute("pulse.time_to_first_token_ms", Math.round(firstOutput * 10) / 10);
  }

  if (event.recordOutputs !== false) {
    span.setOutput(event.objectText === undefined ? answer(event.content) : message(str(event.objectText), []));
  }

  activeTracer().finish(span);
}

/** The AI SDK counts cached tokens inside its input count, as the attributes expect. */
function usage(span: Span, counts: unknown): void {
  span.setUsage(int(get(counts, "inputTokens")), int(get(counts, "outputTokens")));
  cache(span, get(counts, "inputTokenDetails", "cacheReadTokens"), get(counts, "inputTokenDetails", "cacheWriteTokens"));
  set(span, "pulse.usage.reasoning_tokens", get(counts, "outputTokenDetails", "reasoningTokens"));
}

function instructions(value: unknown): unknown[] {
  if (typeof value === "string") {
    return value === "" ? [] : [{ role: "system", content: value }];
  }

  return Array.isArray(value) ? value : value ? [value] : [];
}

/** The parts of an answer as one message, in the shape Pulse records for every provider. */
function answer(content: unknown): unknown {
  const parts = items(content);
  const text = parts.filter((part) => get(part, "type") === "text").map((part) => get(part, "text"));
  const calls = parts
    .filter((part) => get(part, "type") === "tool-call")
    .map((part) => ({ id: get(part, "toolCallId"), name: get(part, "toolName"), arguments: get(part, "input") }));
  return message(text.join("") || null, calls);
}

// -- embeddings and tools ------------------------------------------------------------------------

function startEmbedding(event: Event): void {
  const operation = operationOf(event);
  const span = operation && open(operation, `embed:${String(event.embedCallId)}`, `embeddings ${String(event.modelId)}`, "llm");
  if (span !== undefined) {
    identify(span, event.provider, event.modelId);
    if (event.recordInputs !== false) {
      span.setInput(event.values);
    }
  }
}

function endEmbedding(event: Event): void {
  const span = take(event, `embed:${String(event.embedCallId)}`);
  if (span !== undefined) {
    // The vectors themselves say nothing to a reader.
    span.setUsage(int(get(event, "usage", "tokens")), null);
    activeTracer().finish(span);
  }
}

function startTool(event: Event): void {
  const operation = operationOf(event);
  const call = event.toolCall;
  const span = operation && open(operation, `tool:${String(get(call, "toolCallId"))}`, String(get(call, "toolName")), "tool");
  if (span !== undefined && event.recordInputs !== false) {
    span.setInput(get(call, "input"));
  }
}

function endTool(event: Event): void {
  const span = take(event, `tool:${String(get(event, "toolCall", "toolCallId"))}`);
  if (span === undefined) {
    return;
  }

  if (get(event, "toolOutput", "type") === "tool-error") {
    span.recordError(get(event, "toolOutput", "error"));
  } else if (event.recordOutputs !== false) {
    span.setOutput(get(event, "toolOutput", "output"));
  }

  activeTracer().finish(span);
}

// -- the end -------------------------------------------------------------------------------------

function end(event: Event): void {
  const operation = operations.take(String(event.callId));
  const root = operation?.root;
  if (root === undefined) {
    return;
  }

  if (event.recordOutputs !== false && root.kind === "agent") {
    root.setOutput(event.object ?? answer(get(event, "finalStep", "content") ?? event.content));
  } else if (event.recordOutputs !== false && event.ranking !== undefined) {
    root.setOutput(event.ranking);
  }

  activeTracer().finish(root);
}

/** Ends what is still running: with the event's error, or as a stream that was stopped. */
function close(event: Event, all: boolean): void {
  const operation = operationOf(event);
  if (operation === undefined) {
    return;
  }

  const spans = [...operation.open.values()];
  operation.open.clear();
  if (all) {
    operations.take(String(event.callId));
    if (operation.root !== undefined) {
      spans.push(operation.root);
    }
  }

  for (const span of spans) {
    if (event.error === undefined) {
      span.setAttribute("pulse.stream.incomplete", true);
    } else {
      span.recordError(event.error);
    }

    activeTracer().finish(span);
  }
}
