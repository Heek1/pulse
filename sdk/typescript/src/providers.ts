/**
 * What to record from each provider's requests and responses: OpenAI, Anthropic
 * and Google Gen AI (Gemini).
 *
 * Responses are read by property name only, so these adapters work with the
 * SDKs' objects, with plain JSON, and across SDK versions that add fields;
 * anything missing is simply not recorded. Outputs use one provider-neutral shape,
 * the same as the Python SDK's, so the dashboard and Replay can compare models:
 *
 *     { role: "assistant", content: "...", tool_calls: [{ id, name, arguments }] }
 */

import type { Span } from "./span.js";
import type { Accumulator, Operation, Shape } from "./wrap.js";

type Params = Readonly<Record<string, unknown>>;
type ToolCall = { id: unknown; name: unknown; arguments: unknown };

// Request parameters recorded as OpenTelemetry GenAI attributes.
const OPENAI_PARAMETERS: Readonly<Record<string, string>> = {
  temperature: "gen_ai.request.temperature",
  top_p: "gen_ai.request.top_p",
  max_tokens: "gen_ai.request.max_tokens",
  max_completion_tokens: "gen_ai.request.max_tokens",
  max_output_tokens: "gen_ai.request.max_tokens",
  presence_penalty: "gen_ai.request.presence_penalty",
  frequency_penalty: "gen_ai.request.frequency_penalty",
  seed: "gen_ai.request.seed",
};
const ANTHROPIC_PARAMETERS: Readonly<Record<string, string>> = {
  temperature: "gen_ai.request.temperature",
  top_p: "gen_ai.request.top_p",
  top_k: "gen_ai.request.top_k",
  max_tokens: "gen_ai.request.max_tokens",
};
const GEMINI_PARAMETERS: Readonly<Record<string, string>> = {
  temperature: "gen_ai.request.temperature",
  topP: "gen_ai.request.top_p",
  topK: "gen_ai.request.top_k",
  maxOutputTokens: "gen_ai.request.max_tokens",
  seed: "gen_ai.request.seed",
};

// -- helpers -------------------------------------------------------------------------------------

/** Follows `path` through properties; `undefined` as soon as a step is missing. */
export function get(value: unknown, ...path: string[]): unknown {
  let current = value;
  for (const name of path) {
    if (current === null || (typeof current !== "object" && typeof current !== "function")) {
      return undefined;
    }

    current = (current as Record<string, unknown>)[name];
  }

  return current;
}

export const items = (value: unknown): unknown[] => (Array.isArray(value) ? value : []);
export const int = (value: unknown): number | null => (typeof value === "number" && Number.isInteger(value) ? value : null);
export const str = (value: unknown): string | null => (typeof value === "string" && value !== "" ? value : null);

export function set(span: Span, key: string, value: unknown): void {
  if (typeof value === "boolean" || typeof value === "number" || typeof value === "string") {
    span.setAttribute(key, value);
  }
}

const CACHE_READ = "gen_ai.usage.cache_read.input_tokens";
const CACHE_WRITE = "gen_ai.usage.cache_creation.input_tokens";
const CACHE_WRITE_LONG = "pulse.usage.cache_creation.long_input_tokens";

/** Prompt-cache counts, each a part of the span's input tokens; Pulse prices them at the cache rates. */
export function cache(span: Span, read: unknown, written?: unknown, writtenLong?: unknown): void {
  set(span, CACHE_READ, int(read));
  set(span, CACHE_WRITE, int(written));
  set(span, CACHE_WRITE_LONG, int(writtenLong));
}

export function parameters(span: Span, source: Params, names: Readonly<Record<string, string>>): void {
  for (const [key, attribute] of Object.entries(names)) {
    set(span, attribute, source[key]);
  }
}

function model(span: Span, value: unknown): void {
  if (typeof value === "string" && value !== "") {
    span.model = value;
  }
}

export function dropUndefined(values: Record<string, unknown>): Record<string, unknown> {
  return Object.fromEntries(Object.entries(values).filter(([, value]) => value !== undefined && value !== null));
}

export function message(content: string | null, toolCalls: ToolCall[]): Record<string, unknown> {
  return toolCalls.length > 0 ? { role: "assistant", content, tool_calls: toolCalls } : { role: "assistant", content };
}

function finishReasons(span: Span, reasons: Iterable<unknown>): void {
  const names = [...reasons].filter((reason) => typeof reason === "string" && reason !== "") as string[];
  if (names.length > 0) {
    span.setAttribute("gen_ai.response.finish_reasons", names.join(","));
  }
}

/** Streamed tool arguments arrive as JSON fragments; the text is kept if they do not parse. */
function parseArguments(raw: string): unknown {
  if (raw === "") {
    return {};
  }

  try {
    return JSON.parse(raw) as unknown;
  } catch {
    return raw;
  }
}

const streams = (params: Params): boolean => params.stream === true;

// -- OpenAI: chat completions --------------------------------------------------------------------

function openaiChatRequest(span: Span, params: Params): void {
  model(span, params.model);
  span.setInput({ messages: params.messages });
  parameters(span, params, OPENAI_PARAMETERS);
}

/** OpenAI counts cached tokens inside its input count, as the attributes expect. */
function openaiCache(span: Span, details: unknown): void {
  cache(
    span,
    get(details, "cached_tokens"),
    get(details, "cache_write_tokens"),
    get(details, "cache_write_tokens_details", "ttl_12h_tokens"),
  );
}

function openaiUsage(span: Span, usage: unknown): void {
  span.setUsage(int(get(usage, "prompt_tokens")), int(get(usage, "completion_tokens")));
  openaiCache(span, get(usage, "prompt_tokens_details"));
  set(span, "pulse.usage.reasoning_tokens", get(usage, "completion_tokens_details", "reasoning_tokens"));
}

function openaiChatResponse(span: Span, response: unknown): void {
  model(span, get(response, "model"));
  set(span, "gen_ai.response.id", get(response, "id"));
  openaiUsage(span, get(response, "usage"));
  const choices = items(get(response, "choices"));
  finishReasons(span, choices.map((choice) => get(choice, "finish_reason")));
  const messages = choices.map((choice) => {
    const reply = get(choice, "message");
    const calls = items(get(reply, "tool_calls")).map((call) => ({
      id: get(call, "id"),
      name: get(call, "function", "name"),
      arguments: get(call, "function", "arguments"),
    }));
    return message(str(get(reply, "content")) ?? str(get(reply, "refusal")), calls);
  });
  if (messages.length > 0) {
    span.setOutput(messages.length === 1 ? messages[0] : messages);
  }
}

interface ChoiceState {
  text: string[];
  tools: Map<number, { id: unknown; name: string; arguments: string }>;
  finish: unknown;
}

class OpenAIChatStream implements Accumulator {
  private model: unknown;
  private id: unknown;
  private usage: unknown;
  private readonly choices = new Map<number, ChoiceState>();

  add(chunk: unknown): void {
    this.model = get(chunk, "model") || this.model;
    this.id = get(chunk, "id") || this.id;
    this.usage = get(chunk, "usage") || this.usage; // the last chunk, when include_usage is set
    for (const choice of items(get(chunk, "choices"))) {
      const index = int(get(choice, "index")) ?? 0;
      let state = this.choices.get(index);
      if (state === undefined) {
        state = { text: [], tools: new Map(), finish: null };
        this.choices.set(index, state);
      }

      const delta = get(choice, "delta");
      const text = str(get(delta, "content"));
      if (text !== null) {
        state.text.push(text);
      }

      for (const call of items(get(delta, "tool_calls"))) {
        const position = int(get(call, "index")) ?? 0;
        let tool = state.tools.get(position);
        if (tool === undefined) {
          tool = { id: null, name: "", arguments: "" };
          state.tools.set(position, tool);
        }

        tool.id = get(call, "id") || tool.id;
        tool.name += str(get(call, "function", "name")) ?? "";
        tool.arguments += str(get(call, "function", "arguments")) ?? "";
      }

      state.finish = get(choice, "finish_reason") || state.finish;
    }
  }

  finish(span: Span): void {
    model(span, this.model);
    set(span, "gen_ai.response.id", this.id);
    if (this.usage) {
      openaiUsage(span, this.usage);
    }

    const ordered = [...this.choices.entries()].sort(([a], [b]) => a - b).map(([, state]) => state);
    finishReasons(span, ordered.map((state) => state.finish));
    const messages = ordered.map((state) =>
      message(state.text.join("") || null, [...state.tools.entries()].sort(([a], [b]) => a - b).map(([, tool]) => tool)),
    );
    if (messages.length > 0) {
      span.setOutput(messages.length === 1 ? messages[0] : messages);
    }
  }
}

// -- OpenAI: responses ---------------------------------------------------------------------------

function openaiResponsesRequest(span: Span, params: Params): void {
  model(span, params.model);
  span.setInput(dropUndefined({ instructions: params.instructions, input: params.input }));
  parameters(span, params, OPENAI_PARAMETERS);
}

function openaiResponsesResponse(span: Span, response: unknown): void {
  model(span, get(response, "model"));
  set(span, "gen_ai.response.id", get(response, "id"));
  const usage = get(response, "usage");
  span.setUsage(int(get(usage, "input_tokens")), int(get(usage, "output_tokens")));
  openaiCache(span, get(usage, "input_tokens_details"));
  set(span, "pulse.usage.reasoning_tokens", get(usage, "output_tokens_details", "reasoning_tokens"));
  finishReasons(span, [get(response, "status")]);
  const texts: string[] = [];
  const calls: ToolCall[] = [];
  for (const item of items(get(response, "output"))) {
    const kind = get(item, "type");
    if (kind === "message") {
      for (const part of items(get(item, "content"))) {
        if (get(part, "type") === "output_text") {
          texts.push(str(get(part, "text")) ?? "");
        }
      }
    } else if (kind === "function_call") {
      calls.push({ id: get(item, "call_id"), name: get(item, "name"), arguments: get(item, "arguments") });
    }
  }

  span.setOutput(message(texts.join("") || null, calls));
}

class OpenAIResponsesStream implements Accumulator {
  private final: unknown = null;
  private readonly text: string[] = [];

  add(event: unknown): void {
    const kind = get(event, "type");
    if (kind === "response.output_text.delta") {
      this.text.push(str(get(event, "delta")) ?? "");
    } else if (kind === "response.completed" || kind === "response.incomplete" || kind === "response.failed") {
      this.final = get(event, "response");
    }
  }

  finish(span: Span): void {
    if (this.final) {
      openaiResponsesResponse(span, this.final);
    } else if (this.text.length > 0) {
      span.setOutput(message(this.text.join(""), []));
    }
  }
}

// -- OpenAI: embeddings --------------------------------------------------------------------------

function openaiEmbeddingsRequest(span: Span, params: Params): void {
  model(span, params.model);
  span.setInput(params.input);
}

function openaiEmbeddingsResponse(span: Span, response: unknown): void {
  model(span, get(response, "model"));
  span.setUsage(int(get(response, "usage", "prompt_tokens")), null);
  const data = items(get(response, "data"));
  span.setAttribute("pulse.embeddings.count", data.length);
  if (data.length > 0) {
    const embedding = get(data[0], "embedding");
    // With encoding_format "base64" the vector is a string, and its length says nothing.
    if (Array.isArray(embedding) && embedding.length > 0) {
      span.setAttribute("pulse.embeddings.dimensions", embedding.length);
    }
  }
}

// -- Anthropic: messages -------------------------------------------------------------------------

function anthropicRequest(span: Span, params: Params): void {
  model(span, params.model);
  span.setInput(dropUndefined({ system: params.system, messages: params.messages }));
  parameters(span, params, ANTHROPIC_PARAMETERS);
}

function anthropicUsage(span: Span, usage: unknown, outputOnly = false): void {
  if (!outputOnly) {
    const uncached = int(get(usage, "input_tokens"));
    const read = int(get(usage, "cache_read_input_tokens"));
    const written = int(get(usage, "cache_creation_input_tokens"));
    // Anthropic's input_tokens leaves out what was read from or written to the cache;
    // the span counts the whole prompt, as OpenAI does.
    span.inputTokens = uncached === null ? null : uncached + (read ?? 0) + (written ?? 0);
    cache(span, read, written, get(usage, "cache_creation", "ephemeral_1h_input_tokens"));
  }

  span.outputTokens = int(get(usage, "output_tokens"));
}

function anthropicResponse(span: Span, response: unknown): void {
  model(span, get(response, "model"));
  set(span, "gen_ai.response.id", get(response, "id"));
  anthropicUsage(span, get(response, "usage"));
  finishReasons(span, [get(response, "stop_reason")]);
  const texts: string[] = [];
  const calls: ToolCall[] = [];
  for (const block of items(get(response, "content"))) {
    const kind = get(block, "type");
    if (kind === "text") {
      texts.push(str(get(block, "text")) ?? "");
    } else if (kind === "tool_use") {
      calls.push({ id: get(block, "id"), name: get(block, "name"), arguments: get(block, "input") });
    }
  }

  span.setOutput(message(texts.join("") || null, calls));
}

interface BlockState {
  type: unknown;
  id: unknown;
  name: unknown;
  parts: string[];
}

class AnthropicStream implements Accumulator {
  private message: unknown = null;
  private usage: unknown = null;
  private stopReason: unknown = null;
  private readonly blocks = new Map<number, BlockState>();

  add(event: unknown): void {
    const kind = get(event, "type");
    if (kind === "message_start") {
      this.message = get(event, "message");
    } else if (kind === "content_block_start") {
      const block = get(event, "content_block");
      this.blocks.set(int(get(event, "index")) ?? 0, {
        type: get(block, "type"),
        id: get(block, "id"),
        name: get(block, "name"),
        parts: [str(get(block, "text")) ?? ""],
      });
    } else if (kind === "content_block_delta") {
      const index = int(get(event, "index")) ?? 0;
      let block = this.blocks.get(index);
      if (block === undefined) {
        block = { type: "text", id: null, name: null, parts: [] };
        this.blocks.set(index, block);
      }

      const delta = get(event, "delta");
      block.parts.push(str(get(delta, "text")) ?? str(get(delta, "partial_json")) ?? "");
    } else if (kind === "message_delta") {
      this.usage = get(event, "usage");
      this.stopReason = get(event, "delta", "stop_reason") || this.stopReason;
    }
  }

  finish(span: Span): void {
    if (this.message) {
      model(span, get(this.message, "model"));
      set(span, "gen_ai.response.id", get(this.message, "id"));
      anthropicUsage(span, get(this.message, "usage"));
    }

    if (this.usage) {
      anthropicUsage(span, this.usage, true); // the cumulative output count
    }

    finishReasons(span, [this.stopReason]);
    const texts: string[] = [];
    const calls: ToolCall[] = [];
    for (const [, block] of [...this.blocks.entries()].sort(([a], [b]) => a - b)) {
      if (block.type === "text") {
        texts.push(block.parts.join(""));
      } else if (block.type === "tool_use") {
        calls.push({ id: block.id, name: block.name, arguments: parseArguments(block.parts.join("")) });
      }
    }

    span.setOutput(message(texts.join("") || null, calls));
  }
}

// -- Google Gen AI (Gemini) ----------------------------------------------------------------------

function geminiRequest(span: Span, params: Params): void {
  model(span, params.model);
  const config = get(params, "config");
  span.setInput(dropUndefined({ system: get(config, "systemInstruction"), contents: params.contents }));
  if (typeof config === "object" && config !== null) {
    parameters(span, config as Params, GEMINI_PARAMETERS);
  }
}

function geminiUsage(span: Span, usage: unknown): void {
  const candidates = int(get(usage, "candidatesTokenCount"));
  const thoughts = int(get(usage, "thoughtsTokenCount"));
  // Thinking tokens are billed as output tokens.
  const output = candidates === null && thoughts === null ? null : (candidates ?? 0) + (thoughts ?? 0);
  // Gemini's prompt count already includes what was read from the cache.
  span.setUsage(int(get(usage, "promptTokenCount")), output);
  cache(span, get(usage, "cachedContentTokenCount"));
  set(span, "pulse.usage.reasoning_tokens", thoughts);
}

/** The answer's text and function calls; thought summaries are left out. */
function geminiParts(candidate: unknown, texts: string[], calls: ToolCall[]): void {
  for (const part of items(get(candidate, "content", "parts"))) {
    if (get(part, "thought") === true) {
      continue;
    }

    const text = str(get(part, "text"));
    if (text !== null) {
      texts.push(text);
    }

    const call = get(part, "functionCall");
    if (call !== undefined && call !== null) {
      calls.push({ id: get(call, "id"), name: get(call, "name"), arguments: get(call, "args") });
    }
  }
}

function geminiResponse(span: Span, response: unknown): void {
  // The requested model id is kept for pricing; the version that served the call is an attribute.
  set(span, "gen_ai.response.model", get(response, "modelVersion"));
  set(span, "gen_ai.response.id", get(response, "responseId"));
  geminiUsage(span, get(response, "usageMetadata"));
  const candidates = items(get(response, "candidates"));
  finishReasons(span, candidates.map((candidate) => get(candidate, "finishReason")));
  const texts: string[] = [];
  const calls: ToolCall[] = [];
  if (candidates.length > 0) {
    geminiParts(candidates[0], texts, calls);
  }

  span.setOutput(message(texts.join("") || null, calls));
}

class GeminiStream implements Accumulator {
  private usage: unknown = null;
  private version: unknown = null;
  private id: unknown = null;
  private reason: unknown = null;
  private readonly texts: string[] = [];
  private readonly calls: ToolCall[] = [];

  add(chunk: unknown): void {
    this.usage = get(chunk, "usageMetadata") || this.usage; // cumulative; the last one is complete
    this.version = get(chunk, "modelVersion") || this.version;
    this.id = get(chunk, "responseId") || this.id;
    const candidates = items(get(chunk, "candidates"));
    if (candidates.length > 0) {
      this.reason = get(candidates[0], "finishReason") || this.reason;
      geminiParts(candidates[0], this.texts, this.calls);
    }
  }

  finish(span: Span): void {
    set(span, "gen_ai.response.model", this.version);
    set(span, "gen_ai.response.id", this.id);
    if (this.usage) {
      geminiUsage(span, this.usage);
    }

    finishReasons(span, [this.reason]);
    span.setOutput(message(this.texts.join("") || null, this.calls));
  }
}

// -- shapes --------------------------------------------------------------------------------------

const OPENAI_CHAT: Operation = {
  name: "chat",
  request: openaiChatRequest,
  response: openaiChatResponse,
  stream: (params) => (streams(params) ? new OpenAIChatStream() : null),
};
const OPENAI_RESPONSES: Operation = {
  name: "chat",
  request: openaiResponsesRequest,
  response: openaiResponsesResponse,
  stream: (params) => (streams(params) ? new OpenAIResponsesStream() : null),
};
const OPENAI_EMBEDDINGS: Operation = { name: "embeddings", request: openaiEmbeddingsRequest, response: openaiEmbeddingsResponse };
const ANTHROPIC_MESSAGES: Operation = {
  name: "chat",
  request: anthropicRequest,
  response: anthropicResponse,
  stream: (params) => (streams(params) ? new AnthropicStream() : null),
};
const GEMINI_GENERATE: Operation = { name: "generate_content", request: geminiRequest, response: geminiResponse };
const GEMINI_STREAM: Operation = {
  name: "generate_content",
  request: geminiRequest,
  response: geminiResponse,
  stream: () => new GeminiStream(), // generateContentStream always streams
};

export const OPENAI: Shape = {
  provider: "openai",
  detect: ["chat", "completions", "create"],
  routes: new Map([
    ["chat.completions.create", OPENAI_CHAT],
    ["responses.create", OPENAI_RESPONSES],
    ["embeddings.create", OPENAI_EMBEDDINGS],
  ]),
  rewrap: new Set(["withOptions"]),
};

export const ANTHROPIC: Shape = {
  provider: "anthropic",
  detect: ["messages", "create"],
  routes: new Map([["messages.create", ANTHROPIC_MESSAGES]]),
  rewrap: new Set(["withOptions"]),
};

export const GEMINI: Shape = {
  provider: "google",
  detect: ["models", "generateContent"],
  routes: new Map([
    ["models.generateContent", GEMINI_GENERATE],
    ["models.generateContentStream", GEMINI_STREAM],
  ]),
  rewrap: new Set(),
};

export const SHAPES: readonly Shape[] = [OPENAI, ANTHROPIC, GEMINI];
