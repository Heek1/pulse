/**
 * LangChain and LangGraph: every run becomes a trace, with its model calls, tools,
 * retrievers and graph nodes.
 *
 *     import { langchainHandler } from "pulse-llm/langchain";
 *
 *     pulse.init({ apiKey: "pk_..." });
 *     await graph.invoke(input, { callbacks: [langchainHandler()], runName: "answer_ticket" });
 *
 * Prompts and answers go through Privacy Shield like those of a wrapped client. Steps
 * the application records itself (`pulse.span`, a wrapped client) inside a tool or a node
 * are nested under it, and a run inside `pulse.trace` joins that trace.
 */

import { activeTracer } from "./active.js";
import { first, identify, PARAMETERS, Running, safely, SESSION_KEYS, USER_KEYS } from "./frameworks.js";
import { cache, get, int, items, message, parameters, set, str } from "./providers.js";
import { shared } from "./shared.js";
import type { Span, SpanKind } from "./span.js";
import { currentSpan, follow, innermost } from "./tracer.js";

type Metadata = Record<string, unknown>;

/** The parts of LangChain's callback handler that Pulse implements. */
export interface PulseLangchainHandler {
  /** Makes LangChain call the handler where the step runs, not later from a queue. */
  awaitHandlers: boolean;
  handleChainStart(chain: unknown, inputs: unknown, runId: string, parentRunId?: string, tags?: string[], metadata?: Metadata, runType?: string, runName?: string): void;
  handleChainEnd(outputs: unknown, runId: string, parentRunId?: string, tags?: string[], more?: { inputs?: Metadata }): void;
  handleChainError(error: unknown, runId: string): void;
  handleChatModelStart(model: unknown, messages: unknown[][], runId: string, parentRunId?: string, extra?: Metadata, tags?: string[], metadata?: Metadata): void;
  handleLLMStart(model: unknown, prompts: string[], runId: string, parentRunId?: string, extra?: Metadata, tags?: string[], metadata?: Metadata): void;
  handleLLMNewToken(token: string, index: unknown, runId: string): void;
  handleChatModelStreamEvent(event: unknown, runId: string): void;
  handleLLMEnd(output: unknown, runId: string): void;
  handleLLMError(error: unknown, runId: string): void;
  handleToolStart(tool: unknown, input: string, runId: string, parentRunId?: string, tags?: string[], metadata?: Metadata, runName?: string): void;
  handleToolEnd(output: unknown, runId: string): void;
  handleToolError(error: unknown, runId: string): void;
  handleRetrieverStart(retriever: unknown, query: string, runId: string, parentRunId?: string, tags?: string[], metadata?: Metadata, runName?: string): void;
  handleRetrieverEnd(documents: unknown, runId: string): void;
  handleRetrieverError(error: unknown, runId: string): void;
}

interface Run {
  span: Span;
  started: number;
  /** False for a skipped run, which stands for the nearest recorded run around it. */
  own: boolean;
  firstToken: boolean;
}

const ROLES: Readonly<Record<string, string>> = { human: "user", ai: "assistant" };
// LangChain tags the steps of its sequences, maps and graphs with these.
const INTERNAL_TAGS = ["seq:step", "map:key", "graph:step", "langsmith:"];
const MAX_DEPTH = 8;

const runs = shared("langchain", () => new Running<Run>());
const record = (what: () => void): void => safely("LangChain", what);

/** Records what LangChain and LangGraph run. Pass it in `{ callbacks: [langchainHandler()] }`. */
export function langchainHandler(): PulseLangchainHandler {
  return {
    awaitHandlers: true,
    handleChainStart: (chain, inputs, runId, parentRunId, tags, metadata, runType, runName) =>
      record(() => {
        const parent = runs.get(parentRunId);
        const name = nameOf(chain, runName, "chain");
        if (parent !== undefined && isNode(tags) && parent.span.kind === "chain") {
          parent.span.kind = "agent"; // what has nodes is a graph
        }

        if (parent !== undefined && isPlumbing(name, runType, tags, metadata)) {
          runs.add(runId, { ...parent, own: false });
          return;
        }

        start(runId, parentRunId, name, "chain", unwrap(inputs, "input"), tags, metadata);
      }),
    handleChainEnd: (outputs, runId, _parentRunId, _tags, more) =>
      record(() => {
        end(runId, (span) => {
          // A streamed chain gets its input while it runs, so LangChain names it only here.
          if (more?.inputs !== undefined && (span.input === null || span.input === "")) {
            capture(span, "input", unwrap(more.inputs, "input"));
          }

          capture(span, "output", conclusion(unwrap(outputs, "output")));
        });
      }),
    handleChainError: (error, runId) => record(() => fail(runId, error)),
    handleChatModelStart: (_model, messages, runId, parentRunId, extra, tags, metadata) =>
      record(() => startCall(runId, parentRunId, "chat", { messages: messages.length === 1 ? messages[0] : messages }, extra, tags, metadata)),
    handleLLMStart: (_model, prompts, runId, parentRunId, extra, tags, metadata) =>
      record(() => startCall(runId, parentRunId, "text_completion", prompts.length === 1 ? prompts[0] : prompts, extra, tags, metadata)),
    handleLLMNewToken: (_token, _index, runId) => record(() => firstToken(runId)),
    // The newer way LangChain reports a stream; its first event comes before the model says anything.
    handleChatModelStreamEvent: (event, runId) =>
      record(() => {
        if (get(event, "event") !== "message-start") {
          firstToken(runId);
        }
      }),
    handleLLMEnd: (output, runId) => record(() => end(runId, (span) => readResult(span, output))),
    handleLLMError: (error, runId) => record(() => fail(runId, error)),
    handleToolStart: (tool, input, runId, parentRunId, tags, metadata, runName) =>
      record(() => start(runId, parentRunId, nameOf(tool, runName, "tool"), "tool", parsed(input), tags, metadata)),
    handleToolEnd: (output, runId) =>
      record(() =>
        end(runId, (span) => {
          // A tool called by a model answers with a message; what it says is the result.
          const result = typeOf(output) === undefined ? output : get(output, "content");
          capture(span, "output", parsed(result));
          if (get(output, "status") === "error") {
            span.recordError(typeof result === "string" ? result : JSON.stringify(result));
          }
        }),
      ),
    handleToolError: (error, runId) => record(() => fail(runId, error)),
    handleRetrieverStart: (retriever, query, runId, parentRunId, tags, metadata, runName) =>
      record(() => start(runId, parentRunId, nameOf(retriever, runName, "retriever"), "retrieval", query, tags, metadata)),
    handleRetrieverEnd: (documents, runId) =>
      record(() =>
        end(runId, (span) => {
          const found = items(documents);
          capture(span, "output", found.map((document) => ({ content: get(document, "pageContent"), metadata: get(document, "metadata") })));
          span.setAttribute("pulse.retrieval.documents", found.length);
        }),
      ),
    handleRetrieverError: (error, runId) => record(() => fail(runId, error)),
  };
}

// -- runs ----------------------------------------------------------------------------------------

/** The span of the step LangChain is running in this async context, which it keeps itself. */
function running(): Span | undefined {
  const storage = (globalThis as Record<symbol, unknown>)[Symbol.for("ls:tracing_async_local_storage")];
  const store = (storage as { getStore?: () => unknown } | undefined)?.getStore?.();
  const config = (get(store, "extra") as Record<symbol, unknown> | undefined)?.[Symbol.for("lc:child_config")];
  return runs.get(get(config, "callbacks", "_parentRunId") as string | undefined)?.span;
}

follow("LangChain", running);

function start(
  runId: string,
  parentRunId: string | undefined,
  name: string,
  kind: SpanKind,
  asked: unknown,
  tags: readonly string[] | undefined,
  metadata: Metadata | undefined,
): Span | undefined {
  if (runs.get(runId) !== undefined) {
    return undefined; // the handler was passed twice
  }

  // What the run's config says about the whole trace; used only when the run starts one.
  const trace = {
    name,
    userRef: first(metadata, USER_KEYS),
    sessionRef: first(metadata, SESSION_KEYS),
    tags: (tags ?? []).filter((tag) => !INTERNAL_TAGS.some((prefix) => tag.startsWith(prefix))),
  };
  const span = activeTracer().start(name, kind, trace, innermost(runs.get(parentRunId)?.span, currentSpan()));
  runs.add(runId, { span, started: performance.now(), own: true, firstToken: false });
  capture(span, "input", asked);
  return span;
}

function end(runId: string, read: (span: Span) => void): void {
  const run = runs.take(runId);
  if (run?.own) {
    try {
      read(run.span);
    } finally {
      activeTracer().finish(run.span);
    }
  }
}

function fail(runId: string, error: unknown): void {
  end(runId, (span) => {
    if (get(error, "is_bubble_up") === true) {
      // How LangGraph pauses for a person or jumps to another graph: not a failure.
      span.setAttribute("langgraph.interrupted", true);
    } else if (get(error, "name") === "AbortError") {
      span.setAttribute("pulse.stream.incomplete", true); // the app stopped it
    } else {
      span.recordError(error);
    }
  });
}

function nameOf(serialized: unknown, runName: string | undefined, fallback: string): string {
  return runName || str(get(serialized, "name")) || str(items(get(serialized, "id")).at(-1)) || fallback;
}

const isNode = (tags: readonly string[] | undefined): boolean => (tags ?? []).some((tag) => tag.startsWith("graph:step"));

/** Runs that only pass values along: templates, parsers, unnamed sequences, and what makes up a graph node. */
function isPlumbing(name: string, runType: string | undefined, tags: readonly string[] | undefined, metadata: Metadata | undefined): boolean {
  // `__start__` is the step LangGraph.js itself puts before a graph's first node.
  if (runType === "prompt" || runType === "parser" || name === "__start__" || /^(Runnable|ChannelWrite|Branch<)/.test(name)) {
    return true;
  }

  const insideNode = Boolean(metadata?.langgraph_node) && !isNode(tags);
  return insideNode && (tags ?? []).some((tag) => tag.startsWith("seq:step"));
}

// -- model calls ---------------------------------------------------------------------------------

function startCall(
  runId: string,
  parentRunId: string | undefined,
  operation: string,
  asked: unknown,
  extra: Metadata | undefined,
  tags: readonly string[] | undefined,
  metadata: Metadata | undefined,
): void {
  const invocation = (get(extra, "invocation_params") ?? {}) as Metadata;
  const model = metadata?.ls_model_name ?? invocation.model ?? invocation.model_name;
  const span = start(runId, parentRunId, model ? `${operation} ${String(model)}` : operation, "llm", asked, tags, metadata);
  if (span !== undefined) {
    identify(span, metadata?.ls_provider, model);
    parameters(span, invocation, PARAMETERS);
  }
}

function firstToken(runId: string): void {
  const run = runs.get(runId);
  if (run?.own && !run.firstToken) {
    run.firstToken = true;
    run.span.setAttribute("pulse.stream", true);
    run.span.setAttribute("pulse.time_to_first_token_ms", Math.round((performance.now() - run.started) * 10) / 10);
  }
}

function readResult(span: Span, output: unknown): void {
  const generations = items(get(output, "generations")).flatMap(items);
  const messages = generations.map((generation) => get(generation, "message")).filter((found) => found !== undefined);
  const answers = messages.length > 0 ? messages : generations.map((generation) => message(str(get(generation, "text")), []));
  if (answers.length > 0) {
    capture(span, "output", answers.length === 1 ? answers[0] : answers);
  }

  const about = get(messages[0], "response_metadata");
  const model = str(get(about, "model_name")) ?? str(get(about, "model"));
  if (model !== null) {
    identify(span, span.provider, model);
  }

  set(span, "gen_ai.response.finish_reasons", str(get(about, "finish_reason")) ?? str(get(about, "stop_reason")));
  const counts = messages.map((found) => get(found, "usage_metadata")).find(Boolean);
  if (counts !== undefined) {
    span.setUsage(int(get(counts, "input_tokens")), int(get(counts, "output_tokens")));
    cache(span, get(counts, "input_token_details", "cache_read"), get(counts, "input_token_details", "cache_creation"));
    set(span, "pulse.usage.reasoning_tokens", get(counts, "output_token_details", "reasoning"));
    return;
  }

  const older = get(output, "llmOutput", "tokenUsage");
  if (older !== undefined) {
    span.setUsage(int(get(older, "promptTokens")), int(get(older, "completionTokens")));
  }
}

// -- content -------------------------------------------------------------------------------------

/** Records content only when it is wanted: a graph's state can be large. */
function capture(span: Span, as: "input" | "output", value: unknown): void {
  if (span.captureContent) {
    const content = plain(value);
    if (as === "input") {
      span.setInput(content);
    } else {
      span.setOutput(content);
    }
  }
}

/** The type of a LangChain message, or `undefined` for anything else. */
function typeOf(value: unknown): string | undefined {
  const read = get(value, "getType") ?? get(value, "_getType");
  return typeof read === "function" ? String((read as () => unknown).call(value)) : undefined;
}

/** LangChain's messages in the shape the SDK records for every provider; other values as they are. */
function plain(value: unknown, depth = 0): unknown {
  if (value === null || typeof value !== "object" || depth > MAX_DEPTH) {
    return value;
  }

  const type = typeOf(value);
  if (type !== undefined) {
    const calls = items(get(value, "tool_calls")).map((call) => ({ id: get(call, "id"), name: get(call, "name"), arguments: get(call, "args") }));
    const answered = get(value, "tool_call_id");
    return {
      role: ROLES[type] ?? type,
      content: get(value, "content"),
      ...(calls.length > 0 ? { tool_calls: calls } : {}),
      ...(answered === undefined ? {} : { tool_call_id: answered }),
    };
  }

  if (Array.isArray(value)) {
    return value.map((item) => plain(item, depth + 1));
  }

  const prototype: unknown = Object.getPrototypeOf(value);
  if (prototype !== Object.prototype && prototype !== null) {
    return value;
  }

  return Object.fromEntries(
    Object.entries(value).map(([key, item]) => [key, key === "messages" ? conversation(item, depth + 1) : plain(item, depth + 1)]),
  );
}

/** Messages can also be given as `["user", "Hi"]` or plain text; they are recorded alike. */
function conversation(messages: unknown, depth: number): unknown {
  const list = typeof messages === "string" || typeOf(messages) !== undefined ? [messages] : messages;
  if (!Array.isArray(list)) {
    return plain(messages, depth);
  }

  return list.map((item: unknown) => {
    if (typeof item === "string") {
      return { role: "user", content: item };
    }

    if (Array.isArray(item) && item.length === 2 && typeof item[0] === "string") {
      return { role: ROLES[item[0]] ?? item[0], content: item[1] as unknown };
    }

    return plain(item, depth);
  });
}

/** A graph returns its whole conversation; its last message is the answer. */
function conclusion(outputs: unknown): unknown {
  const last = items(get(outputs, "messages")).at(-1);
  return typeOf(last) !== undefined && Object.keys(outputs as object).length === 1 ? last : outputs;
}

/** LangChain wraps a plain value as `{ input: value }` or `{ output: value }`. */
function unwrap(value: unknown, key: string): unknown {
  return value !== null && typeof value === "object" && typeOf(value) === undefined && Object.keys(value).length === 1 && key in value
    ? (value as Metadata)[key]
    : value;
}

/** Tools get and return JSON as text. */
function parsed(value: unknown): unknown {
  if (typeof value !== "string" || !/^\s*[[{]/.test(value)) {
    return value;
  }

  try {
    return JSON.parse(value) as unknown;
  } catch {
    return value;
  }
}
