/** `pulse-llm/langchain` with LangChain and LangGraph themselves, and a model that answers from a script. */

import type { CallbackHandlerMethods } from "@langchain/core/callbacks/base";
import type { CallbackManagerForLLMRun } from "@langchain/core/callbacks/manager";
import { BaseChatModel } from "@langchain/core/language_models/chat_models";
import { AIMessage, AIMessageChunk, type BaseMessage } from "@langchain/core/messages";
import { StringOutputParser } from "@langchain/core/output_parsers";
import { ChatGenerationChunk, type ChatResult } from "@langchain/core/outputs";
import { ChatPromptTemplate } from "@langchain/core/prompts";
import { BaseRetriever } from "@langchain/core/retrievers";
import { RunnableLambda } from "@langchain/core/runnables";
import { tool } from "@langchain/core/tools";
import { FakeLLM } from "@langchain/core/utils/testing";
import { Annotation, interrupt, MemorySaver, MessagesAnnotation, START, StateGraph } from "@langchain/langgraph";
import { ToolNode, toolsCondition } from "@langchain/langgraph/prebuilt";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import { z } from "zod";
import * as pulse from "../src/index.js";
import { langchainHandler } from "../src/langchain.js";
import { Span, type WireSpan } from "../src/span.js";
import { captureLog, fakeFetch } from "./helpers.js";

let api: ReturnType<typeof fakeFetch>;

beforeEach(() => {
  api = fakeFetch();
  pulse.init({ apiKey: "pk_test", endpoint: "https://pulse.test", fetch: api.fetch });
});

afterEach(async () => {
  await pulse.shutdown();
});

const usage = { input_tokens: 1200, output_tokens: 34, total_tokens: 1234, input_token_details: { cache_read: 1000 }, output_token_details: { reasoning: 20 } };

const about = { model_name: "gpt-4.1-mini-2025-04-14", finish_reason: "stop" };

const say = (content: string, ...calls: Array<{ name: string; args: Record<string, unknown>; id: string }>) =>
  Object.assign(new AIMessage({ content, tool_calls: calls }), { usage_metadata: usage, response_metadata: about });
const use = (name: string, args: Record<string, unknown>) => say("", { name, args, id: "call-1" });

/** Answers with the next of `answers`; an error among them is thrown. */
class ScriptedModel extends BaseChatModel {
  constructor(private readonly answers: Array<AIMessage | Error>) {
    super({});
  }

  _llmType() {
    return "scripted";
  }

  override invocationParams() {
    return { model: "gpt-4.1-mini", temperature: 0.2, max_tokens: 500 };
  }

  override getLsParams() {
    return { ls_provider: "azure", ls_model_name: "gpt-4.1-mini", ls_model_type: "chat" as const };
  }

  private next(): AIMessage {
    const answer = this.answers.shift()!;
    if (answer instanceof Error) {
      throw answer;
    }

    return answer;
  }

  async _generate(): Promise<ChatResult> {
    const message = this.next();
    return { generations: [{ text: String(message.content), message }] };
  }

  override async *_streamResponseChunks(_messages: BaseMessage[], _options: unknown, run?: CallbackManagerForLLMRun): AsyncGenerator<ChatGenerationChunk> {
    const answer = this.next();
    for (const text of String(answer.content).split(/(?<= )/)) {
      yield new ChatGenerationChunk({ text, message: new AIMessageChunk({ content: text }) });
      await run?.handleLLMNewToken(text);
    }

    yield new ChatGenerationChunk({ text: "", message: Object.assign(new AIMessageChunk(""), { usage_metadata: usage, response_metadata: about }) });
  }
}

const getOrder = tool(async ({ number }) => pulse.span({ name: "query orders", kind: "retrieval" }, () => `Order ${number} shipped`), {
  name: "get_order",
  description: "Find an order.",
  schema: z.object({ number: z.number() }),
});

function agent(model: ScriptedModel) {
  return new StateGraph(MessagesAnnotation)
    .addNode("model", async (state) => ({ messages: [await model.invoke(state.messages)] }))
    .addNode("tools", new ToolNode([getOrder]))
    .addEdge(START, "model")
    .addConditionalEdges("model", toolsCondition)
    .addEdge("tools", "model")
    .compile({ name: "support" });
}

const callbacks = [langchainHandler()];

async function sent(): Promise<WireSpan[]> {
  await pulse.flush();
  return api.spans();
}

/** Each span's kind and name with its parent's name. */
function tree(spans: WireSpan[]): string[] {
  const names = new Map(spans.map((span) => [span.spanId, span.name]));
  return spans.map((span) => `${names.get(span.parentSpanId ?? "") ?? ""} > ${span.kind} ${span.name}`).sort();
}

const named = (spans: WireSpan[], name: string) => spans.find((span) => span.name === name)!;
const prompt = ChatPromptTemplate.fromMessages([
  ["system", "Be brief."],
  ["user", "{question}"],
]);

test("a chain is a trace with its model call and no plumbing", async () => {
  const chain = prompt.pipe(new ScriptedModel([say("It ships tomorrow.")])).pipe(new StringOutputParser());

  const config = { callbacks, runName: "answer", tags: ["beta"], metadata: { sessionId: "chat-1", userId: "user-7" } };
  expect(await chain.invoke({ question: "Where is order 7?" }, config)).toBe("It ships tomorrow.");

  const spans = await sent();
  expect(tree(spans)).toEqual([" > chain answer", "answer > llm chat gpt-4.1-mini"]);
  const root = named(spans, "answer");
  expect(root.trace).toEqual({ name: "answer", userRef: "user-7", sessionRef: "chat-1", tags: ["beta"] });
  expect([root.input, root.output]).toEqual([{ question: "Where is order 7?" }, "It ships tomorrow."]);
  const call = named(spans, "chat gpt-4.1-mini");
  expect(call).toMatchObject({ provider: "openai", model: "gpt-4.1-mini-2025-04-14", inputTokens: 1200, outputTokens: 34 });
  expect(call.input).toEqual({ messages: [{ role: "system", content: "Be brief." }, { role: "user", content: "Where is order 7?" }] });
  expect(call.output).toEqual({ role: "assistant", content: "It ships tomorrow." });
  expect(call.attributes).toEqual({
    "gen_ai.request.temperature": 0.2,
    "gen_ai.request.max_tokens": 500,
    "gen_ai.response.finish_reasons": "stop",
    "gen_ai.usage.cache_read.input_tokens": 1000,
    "pulse.usage.reasoning_tokens": 20,
  });
});

test("a streamed chain records its question and the first token", async () => {
  const chain = prompt.pipe(new ScriptedModel([say("It ships tomorrow.")])).pipe(new StringOutputParser());

  let text = "";
  for await (const chunk of await chain.stream({ question: "Where?" }, { callbacks, runName: "answer" })) {
    text += chunk;
  }

  expect(text).toBe("It ships tomorrow.");
  const spans = await sent();
  expect(named(spans, "answer")).toMatchObject({ input: { question: "Where?" }, output: "It ships tomorrow." });
  const call = named(spans, "chat gpt-4.1-mini");
  expect(call).toMatchObject({ inputTokens: 1200, outputTokens: 34, attributes: { "pulse.stream": true } });
  expect(call.attributes!["pulse.time_to_first_token_ms"]).toBeGreaterThanOrEqual(0);
});

test("the first token is also known when LangChain streams in events", async () => {
  const events: unknown[] = [];
  const other = { lc_prefer_chat_model_stream_events: true, handleChatModelStreamEvent: (event: unknown) => void events.push(event) };
  await new ScriptedModel([say("It ships tomorrow.")]).invoke("Where?", { callbacks: [...callbacks, other] });

  expect(events.length).toBeGreaterThan(1);
  const [call] = await sent();
  expect(call).toMatchObject({ inputTokens: 1200, attributes: { "pulse.stream": true, "pulse.time_to_first_token_ms": expect.any(Number) } });
});

test("a graph is an agent with nodes and tools", async () => {
  const graph = agent(new ScriptedModel([use("get_order", { number: 7 }), say("It shipped.")]));

  await graph.invoke({ messages: [{ role: "user", content: "Where is order 7?" }] }, { callbacks, configurable: { thread_id: "t-1" } });

  const spans = await sent();
  expect(tree(spans)).toEqual([
    " > agent support",
    "get_order > retrieval query orders",
    "model > llm chat gpt-4.1-mini",
    "model > llm chat gpt-4.1-mini",
    "support > chain model",
    "support > chain model",
    "support > chain tools",
    "tools > tool get_order",
  ]);
  expect(new Set(spans.map((span) => span.traceId)).size).toBe(1);
  const root = named(spans, "support");
  expect(root.input).toEqual({ messages: [{ role: "user", content: "Where is order 7?" }] });
  expect(root.output).toEqual({ role: "assistant", content: "It shipped." });
  expect(named(spans, "get_order")).toMatchObject({ input: { number: 7 }, output: "Order 7 shipped" });
  expect(spans.find((span) => span.kind === "llm")!.output).toEqual({
    role: "assistant",
    content: "",
    tool_calls: [{ id: "call-1", name: "get_order", arguments: { number: 7 } }],
  });
});

test("parallel runs do not mix, and join the trace around them", async () => {
  const answer = (name: string) =>
    RunnableLambda.from(async (question: string) => pulse.span(`look up ${name}`, async () => question)).invoke("?", { callbacks, runName: name });
  await pulse.trace("batch", () => Promise.all(["a", "b", "c"].map(answer)));

  expect(tree(await sent())).toEqual([
    " > chain batch",
    "a > chain look up a",
    "b > chain look up b",
    "batch > chain a",
    "batch > chain b",
    "batch > chain c",
    "c > chain look up c",
  ]);
});

test("content is masked, and the call carries its prompt version", async () => {
  await pulse.prompt({ name: "support", version: 3 }, () => new ScriptedModel([say("Write to jane@example.com")]).invoke("I am jane@example.com", { callbacks }));

  const [call] = await sent();
  expect(JSON.stringify(call)).not.toContain("jane@example.com");
  expect(call!.attributes).toMatchObject({ "pulse.privacy.email": 2, "gen_ai.prompt.name": "support" });
});

class Shelf extends BaseRetriever {
  lc_namespace = ["test"];

  override async _getRelevantDocuments(query: string) {
    if (query === "fail") {
      throw new TypeError("no database");
    }

    return [{ pageContent: "Refunds take 5 days.", metadata: { source: "faq.md" } }];
  }
}

test("a retriever records what it found", async () => {
  await new Shelf().invoke("refunds", { callbacks });
  await expect(new Shelf().invoke("fail", { callbacks })).rejects.toThrow("no database");

  const [found, failed] = await sent();
  expect(found).toMatchObject({ kind: "retrieval", input: "refunds", attributes: { "pulse.retrieval.documents": 1 } });
  expect(found!.output).toEqual([{ content: "Refunds take 5 days.", metadata: { source: "faq.md" } }]);
  expect(failed!.errorMessage).toBe("TypeError: no database");
});

test("failures are recorded where they happened", async () => {
  await expect(new ScriptedModel([new RangeError("too slow")]).invoke("Hello", { callbacks, runName: "answer" })).rejects.toThrow("too slow");
  const broken = tool(
    async () => {
      throw new RangeError("no such order");
    },
    { name: "broken", schema: z.object({}) },
  );
  await expect(broken.invoke({}, { callbacks })).rejects.toThrow("no such order");

  expect((await sent()).map((span) => [span.name, span.errorMessage])).toEqual([
    ["chat gpt-4.1-mini", "RangeError: too slow"],
    ["broken", "RangeError: no such order"],
  ]);
});

test("waiting for a person is not a failure", async () => {
  const graph = new StateGraph(Annotation.Root({ approved: Annotation<boolean> }))
    .addNode("approve", () => ({ approved: interrupt<string, boolean>("Refund 120 EUR?") }))
    .addEdge(START, "approve")
    .compile({ checkpointer: new MemorySaver(), name: "refunds" });
  await graph.invoke({ approved: false }, { callbacks, configurable: { thread_id: "t-1" } });

  const spans = await sent();
  expect(spans.map((span) => [span.name, span.status])).toEqual([
    ["approve", "ok"],
    ["refunds", "ok"],
  ]);
  expect(spans[0]!.attributes).toEqual({ "langgraph.interrupted": true });
});

test("a completion model", async () => {
  await new FakeLLM({ response: "Tomorrow." }).invoke("When?", { callbacks });

  expect(await sent()).toMatchObject([{ name: "text_completion", kind: "llm", input: "When?", output: { role: "assistant", content: "Tomorrow." } }]);
});

test("a handler passed twice records a run once", async () => {
  const model = new ScriptedModel([say("Hi")]);
  model.callbacks = [langchainHandler()];
  await model.invoke("Hello", { callbacks });

  expect(await sent()).toHaveLength(1);
});

test("a problem in Pulse never reaches the chain", async () => {
  const log = captureLog();
  pulse.init({ apiKey: "pk_test", endpoint: "https://pulse.test", fetch: api.fetch, logger: log.logger });
  vi.spyOn(Span.prototype, "setInput").mockImplementation(() => {
    throw new Error("bug");
  });

  const answer = await new ScriptedModel([say("Hi")]).invoke("Hello", { callbacks });

  vi.restoreAllMocks();
  expect(answer.content).toBe("Hi");
  expect(log.warnings.join()).toContain("could not record a step of LangChain");
});

test("the types agree with LangChain's without importing them", () => {
  const handler: CallbackHandlerMethods = langchainHandler();
  expect(handler.handleChainStart).toBeTypeOf("function");
});
