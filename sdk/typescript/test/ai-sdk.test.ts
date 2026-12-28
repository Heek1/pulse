/** `pulse-llm/ai-sdk` with the Vercel AI SDK itself and its mock models. */

import { embed, embedMany, generateObject, generateText, isStepCount, jsonSchema, registerTelemetry, streamText, type Telemetry, tool } from "ai";
import { MockEmbeddingModelV4, MockLanguageModelV4, simulateReadableStream } from "ai/test";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import { pulseTelemetry } from "../src/ai-sdk.js";
import { identify, Running } from "../src/frameworks.js";
import * as pulse from "../src/index.js";
import { Span, type WireSpan } from "../src/span.js";
import { captureLog, fakeFetch } from "./helpers.js";

type Generate = Extract<NonNullable<ConstructorParameters<typeof MockLanguageModelV4>[0]>["doGenerate"], (...args: never[]) => unknown>;
type Result = Awaited<ReturnType<Generate>>;
type Content = Result["content"];

let api: ReturnType<typeof fakeFetch>;
const telemetry = { integrations: pulseTelemetry(), functionId: "answer_ticket" };

beforeEach(() => {
  vi.stubGlobal("AI_SDK_LOG_WARNINGS", false);
  api = fakeFetch();
  pulse.init({ apiKey: "pk_test", endpoint: "https://pulse.test", fetch: api.fetch });
});

afterEach(async () => {
  await pulse.shutdown();
  vi.unstubAllGlobals();
});

const usage: Result["usage"] = {
  inputTokens: { total: 1200, noCache: 200, cacheRead: 1000, cacheWrite: 0 },
  outputTokens: { total: 34, text: 14, reasoning: 20 },
};

/** A model that gives `answers` in turn; an error among them is thrown. */
function model(...answers: Array<Content | Error>) {
  return new MockLanguageModelV4({
    provider: "openai.responses",
    modelId: "gpt-4.1-mini",
    doGenerate: async () => {
      const content = answers.shift()!;
      if (content instanceof Error) {
        throw content;
      }

      return { content, usage, finishReason: { unified: "stop", raw: "stop" }, warnings: [], response: { id: "resp-1", modelId: "gpt-4.1-mini-2025-04-14" } };
    },
  });
}

function streaming(...words: string[]) {
  return new MockLanguageModelV4({
    provider: "openai.responses",
    modelId: "gpt-4.1-mini",
    doStream: async () => ({
      stream: simulateReadableStream({
        chunks: [
          { type: "text-start" as const, id: "1" },
          ...words.map((delta) => ({ type: "text-delta" as const, id: "1", delta })),
          { type: "text-end" as const, id: "1" },
          { type: "finish" as const, finishReason: { unified: "stop" as const, raw: "stop" }, usage },
        ],
      }),
    }),
  });
}

const say = (text: string): Content => [{ type: "text", text }];
const use = (toolName: string, input: unknown): Content => [{ type: "tool-call", toolCallId: "call-1", toolName, input: JSON.stringify(input) }];

const getOrder = tool({
  description: "Find an order.",
  inputSchema: jsonSchema<{ number: number }>({ type: "object", properties: { number: { type: "number" } } }),
  execute: async ({ number }) => {
    if (number === 0) {
      throw new RangeError("no such order");
    }

    return pulse.span({ name: "query orders", kind: "retrieval" }, () => ({ number, state: "shipped" }));
  },
});

async function sent(): Promise<WireSpan[]> {
  await pulse.flush();
  return api.spans();
}

/** Each span's name with its parent's. */
function tree(spans: WireSpan[]): Array<[string, string | undefined]> {
  const names = new Map(spans.map((span) => [span.spanId, span.name]));
  return spans.map((span): [string, string | undefined] => [span.name, names.get(span.parentSpanId ?? "")]).sort((a, b) => (JSON.stringify(a) < JSON.stringify(b) ? -1 : 1));
}

const named = (spans: WireSpan[], name: string) => spans.find((span) => span.name === name)!;

test("generateText is an agent with its model calls and tools", async () => {
  await generateText({
    model: model(use("getOrder", { number: 7 }), say("It shipped.")),
    instructions: "Be brief.",
    prompt: "Where is order 7?",
    tools: { getOrder },
    stopWhen: isStepCount(3),
    temperature: 0.2,
    maxOutputTokens: 500,
    headers: { authorization: "Bearer not-for-pulse" },
    telemetry,
  });

  const spans = await sent();
  expect(tree(spans)).toEqual([
    ["answer_ticket", undefined],
    ["chat gpt-4.1-mini", "answer_ticket"],
    ["chat gpt-4.1-mini", "answer_ticket"],
    ["getOrder", "answer_ticket"],
    ["query orders", "getOrder"],
  ]);
  const root = named(spans, "answer_ticket");
  expect(root).toMatchObject({ kind: "agent", trace: { name: "answer_ticket" }, output: { role: "assistant", content: "It shipped." } });
  expect(root.input).toEqual({ messages: [{ role: "user", content: "Where is order 7?" }] });
  expect(root).not.toHaveProperty("inputTokens"); // only model calls are counted
  const call = named(spans, "chat gpt-4.1-mini");
  expect(call).toMatchObject({ kind: "llm", provider: "openai", model: "gpt-4.1-mini-2025-04-14", inputTokens: 1200, outputTokens: 34 });
  expect(call.input).toEqual({ messages: [{ role: "system", content: "Be brief." }, { role: "user", content: "Where is order 7?" }] });
  expect(call.output).toEqual({ role: "assistant", content: null, tool_calls: [{ id: "call-1", name: "getOrder", arguments: { number: 7 } }] });
  expect(call.attributes).toEqual({
    "gen_ai.request.temperature": 0.2,
    "gen_ai.request.max_tokens": 500,
    "gen_ai.response.id": "resp-1",
    "gen_ai.response.finish_reasons": "stop",
    "gen_ai.usage.cache_read.input_tokens": 1000,
    "gen_ai.usage.cache_creation.input_tokens": 0,
    "pulse.usage.reasoning_tokens": 20,
  });
  expect(named(spans, "getOrder")).toMatchObject({ kind: "tool", input: { number: 7 }, output: { number: 7, state: "shipped" } });
  expect(JSON.stringify(spans)).not.toContain("not-for-pulse");
});

test("a stream joins the trace around it, with its first token and prompt version", async () => {
  const text = await pulse.trace("ticket", () =>
    pulse.prompt({ name: "support", version: 3 }, async () => {
      const result = streamText({ model: streaming("It ", "shipped."), prompt: "I am jane@example.com", telemetry });
      return result.text;
    }),
  );

  expect(text).toBe("It shipped.");
  const spans = await sent();
  expect(tree(spans)).toEqual([
    ["answer_ticket", "ticket"],
    ["chat gpt-4.1-mini", "answer_ticket"],
    ["ticket", undefined],
  ]);
  const call = named(spans, "chat gpt-4.1-mini");
  expect(call.output).toEqual({ role: "assistant", content: "It shipped." });
  expect(call.attributes).toMatchObject({ "pulse.stream": true, "gen_ai.prompt.name": "support", "gen_ai.prompt.version": "3" });
  expect(call.attributes!["pulse.time_to_first_token_ms"]).toBeGreaterThanOrEqual(0);
  expect(JSON.stringify(spans)).not.toContain("jane@example.com");
});

test("what the AI SDK is told not to record stays out", async () => {
  await generateText({
    model: model(use("getOrder", { number: 7 })),
    prompt: "Where is order 7?",
    tools: { getOrder },
    telemetry: { ...telemetry, recordInputs: false, recordOutputs: false },
  });

  for (const span of await sent()) {
    if (span.name !== "query orders") {
      expect([span.input, span.output]).toEqual([undefined, undefined]);
    }
  }
});

test("user and session come from the runtime context the call includes", async () => {
  await generateText({
    model: model(say("Hi")),
    prompt: "Hello",
    runtimeContext: { userId: "user-7", chatId: "chat-1", plan: "pro" },
    telemetry: { ...telemetry, includeRuntimeContext: { userId: true, chatId: true } },
  });

  expect(named(await sent(), "answer_ticket").trace).toEqual({ name: "answer_ticket", userRef: "user-7", sessionRef: "chat-1" });
});

test("failures are recorded where they happened", async () => {
  const failing = generateText({ model: model(new Error("overloaded")), prompt: "Hello", maxRetries: 0, telemetry });
  await expect(failing).rejects.toThrow("overloaded");
  await generateText({ model: model(use("getOrder", { number: 0 })), prompt: "Hello", tools: { getOrder }, telemetry });

  const spans = await sent();
  expect(spans.map((span) => [span.name, span.errorMessage])).toEqual([
    ["chat gpt-4.1-mini", "Error: overloaded"],
    ["answer_ticket", "Error: overloaded"],
    ["chat gpt-4.1-mini", undefined],
    ["getOrder", "RangeError: no such order"],
    ["answer_ticket", undefined],
  ]);
});

test("a stream that is stopped is not a failure", async () => {
  const controller = new AbortController();
  const stopped = streamText({ model: streaming("It ", "shipped", "."), prompt: "Hello", abortSignal: controller.signal, telemetry });
  for await (const _ of stopped.textStream) {
    controller.abort();
  }

  const spans = await sent();
  expect(spans.map((span) => [span.name, span.status, span.attributes!["pulse.stream.incomplete"]])).toEqual([
    ["chat gpt-4.1-mini", "ok", true],
    ["answer_ticket", "ok", true],
  ]);
});

test("a tool that asks a model again keeps its calls under itself", async () => {
  const ask = tool({
    inputSchema: jsonSchema<object>({ type: "object" }),
    execute: async () => (await generateText({ model: model(say("Yes")), prompt: "Refundable?", telemetry: { ...telemetry, functionId: "policy" } })).text,
  });
  await generateText({ model: model(use("ask", {})), prompt: "Refund me", tools: { ask }, telemetry });

  expect(tree(await sent())).toEqual([
    ["answer_ticket", undefined],
    ["ask", "answer_ticket"],
    ["chat gpt-4.1-mini", "answer_ticket"],
    ["chat gpt-4.1-mini", "policy"],
    ["policy", "ask"],
  ]);
});

test("objects and embeddings", async () => {
  await generateObject({ model: model(say('{"ok":true}')), schema: jsonSchema({ type: "object" }), prompt: "Is it ok?", telemetry });
  const vectors = new MockEmbeddingModelV4({
    provider: "openai.embedding",
    modelId: "text-embedding-3-small",
    maxEmbeddingsPerCall: 1,
    doEmbed: async ({ values }) => ({ embeddings: values.map(() => [0.125, 0.25]), usage: { tokens: 3 }, warnings: [] }),
  });
  await embed({ model: vectors, value: "one", telemetry });
  await embedMany({ model: vectors, values: ["one", "two"], telemetry: { ...telemetry, functionId: "index" } });

  const spans = await sent();
  expect(tree(spans)).toEqual([
    ["answer_ticket", undefined],
    ["chat gpt-4.1-mini", "answer_ticket"],
    ["embeddings text-embedding-3-small", "index"],
    ["embeddings text-embedding-3-small", "index"],
    ["embeddings text-embedding-3-small", undefined],
    ["index", undefined],
  ]);
  expect(named(spans, "chat gpt-4.1-mini").output).toEqual({ role: "assistant", content: '{"ok":true}' });
  expect(named(spans, "answer_ticket").output).toEqual({ ok: true });
  const embedding = named(spans, "embeddings text-embedding-3-small");
  expect(embedding).toMatchObject({ kind: "llm", provider: "openai", inputTokens: 3, input: ["one"], trace: { name: "answer_ticket" } });
  expect(JSON.stringify(spans)).not.toContain("0.125");
});

test("registered for the whole process, even twice, a call is recorded once", async () => {
  const registered: Telemetry = pulseTelemetry(); // the types agree without importing them
  registerTelemetry(registered);
  registerTelemetry(pulseTelemetry());

  await generateText({ model: model(say("Hi")), prompt: "Hello" });

  expect(tree(await sent())).toEqual([
    ["chat gpt-4.1-mini", "generateText"],
    ["generateText", undefined],
  ]);
});

test("a problem in Pulse never reaches the call", async () => {
  const log = captureLog();
  pulse.init({ apiKey: "pk_test", endpoint: "https://pulse.test", fetch: api.fetch, logger: log.logger });
  vi.spyOn(Span.prototype, "setInput").mockImplementation(() => {
    throw new Error("bug");
  });

  const { text } = await generateText({ model: model(say("Hi")), prompt: "Hello", telemetry });

  vi.restoreAllMocks();
  expect(text).toBe("Hi");
  expect(log.warnings.join()).toContain("could not record a step of the AI SDK");
});

test("what never ends is forgotten, the oldest first", () => {
  const running = new Running<number>(2);
  ["a", "b", "c"].forEach((id, index) => running.add(id, index));
  expect([running.get("a"), running.get("b"), running.take("c"), running.take("c")]).toEqual([undefined, 1, 2, undefined]);
});

test("a gateway's response can name the model with its owner or alone", () => {
  const span = new Span("0".repeat(32), "0".repeat(16), null, "llm", "chat", 0, true, true);
  identify(span, "gateway", "mistralai/mistral-large");
  identify(span, "gateway", "mistral-large-2512");
  expect([span.provider, span.model]).toEqual(["mistral", "mistral-large-2512"]);
  identify(span, span.provider, "mistralai/mistral-large-2512"); // LangChain names only the model at the end
  expect([span.provider, span.model]).toEqual(["mistral", "mistral-large-2512"]);
});

test.each([
  ["openai.chat", "gpt-5", "openai", "gpt-5"],
  ["azure.responses", "gpt-5", "openai", "gpt-5"],
  ["google.generative-ai", "models/gemini-3-pro", "google", "gemini-3-pro"],
  ["google.vertex.chat", "gemini-3-pro", "google", "gemini-3-pro"],
  ["vertex.anthropic.messages", "claude-sonnet-5", "anthropic", "claude-sonnet-5"],
  ["gateway", "openai/gpt-5", "openai", "gpt-5"],
  ["openrouter.chat", "anthropic/claude-sonnet-5", "anthropic", "claude-sonnet-5"],
  ["openrouter", "mistralai/mistral-large", "mistral", "mistral-large"],
  ["gateway", "gpt-5", "gateway", "gpt-5"],
  ["huggingface", "meta-llama/Llama-4", "huggingface", "meta-llama/Llama-4"],
  [undefined, undefined, null, null],
])("%s with %s is %s's %s", (provider, id, expectedProvider, expectedModel) => {
  const span = new Span("0".repeat(32), "0".repeat(16), null, "llm", "chat", 0, true, true);
  identify(span, provider, id);
  expect([span.provider, span.model]).toEqual([expectedProvider, expectedModel]);
});
