import { afterEach, describe, expect, it } from "vitest";
import * as pulse from "../src/index.js";
import type { WireSpan } from "../src/span.js";
import { Anthropic, FakeAPIPromise, FakeStream, OpenAI } from "./fakes.js";
import { captureLog, fakeFetch } from "./helpers.js";

function setup(options: pulse.PulseOptions = {}) {
  const server = fakeFetch();
  const log = captureLog();
  pulse.init({ apiKey: "pk_test", fetch: server.fetch, flushIntervalMs: 60_000, logger: log.logger, ...options });
  return {
    warnings: log.warnings,
    async sent(): Promise<WireSpan[]> {
      await pulse.flush();
      return server.spans();
    },
  };
}

afterEach(async () => {
  await pulse.shutdown();
});

const CHAT_REPLY = {
  id: "chatcmpl-1",
  model: "gpt-5-2026-08-07",
  choices: [{ index: 0, finish_reason: "stop", message: { role: "assistant", content: "Paris." } }],
  usage: { prompt_tokens: 20, completion_tokens: 2, prompt_tokens_details: { cached_tokens: 8 }, completion_tokens_details: { reasoning_tokens: 0 } },
};

const MESSAGES = [{ role: "user", content: "Capital of France?" }];

describe("wrap: OpenAI chat completions", () => {
  it("records the call and returns the SDK's result unchanged", async () => {
    const server = setup();
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));
    const reply = await client.chat.completions.create({ model: "gpt-5", messages: MESSAGES, temperature: 0.2, max_completion_tokens: 50 });
    expect(reply).toBe(CHAT_REPLY);

    const [span] = await server.sent();
    expect(span).toMatchObject({
      kind: "llm",
      name: "chat gpt-5",
      provider: "openai",
      model: "gpt-5-2026-08-07",
      inputTokens: 20,
      outputTokens: 2,
      status: "ok",
      input: { messages: MESSAGES },
      output: { role: "assistant", content: "Paris." },
      attributes: {
        "gen_ai.request.temperature": 0.2,
        "gen_ai.request.max_tokens": 50,
        "gen_ai.response.id": "chatcmpl-1",
        "gen_ai.response.finish_reasons": "stop",
        "gen_ai.usage.cache_read.input_tokens": 8,
        "pulse.usage.reasoning_tokens": 0,
      },
    });
  });

  it("keeps the SDK's promise methods, such as withResponse()", async () => {
    const server = setup();
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));
    const pending = client.chat.completions.create({ model: "gpt-5", messages: MESSAGES });
    expect(pending).toBeInstanceOf(Promise);
    const { data, response } = await pending.withResponse();
    expect(data).toBe(CHAT_REPLY);
    expect(response.status).toBe(200);
    expect(await server.sent()).toHaveLength(1);
  });

  it("records tool calls and refusals", async () => {
    const server = setup();
    const client = pulse.wrap(
      new OpenAI({
        chat: () => ({
          model: "gpt-5",
          choices: [
            {
              finish_reason: "tool_calls",
              message: { content: null, tool_calls: [{ id: "call_1", type: "function", function: { name: "weather", arguments: '{"city":"Paris"}' } }] },
            },
          ],
        }),
      }),
    );
    await client.chat.completions.create({ model: "gpt-5", messages: MESSAGES });
    const [span] = await server.sent();
    expect(span?.output).toEqual({
      role: "assistant",
      content: null,
      tool_calls: [{ id: "call_1", name: "weather", arguments: '{"city":"Paris"}' }],
    });
  });

  it("marks the span failed when the API call fails, and passes the error on", async () => {
    const server = setup();
    const client = pulse.wrap(
      new OpenAI({
        chat: () => {
          throw Object.assign(new Error("429 Rate limit reached"), { name: "RateLimitError" });
        },
      }),
    );
    await expect(client.chat.completions.create({ model: "gpt-5", messages: MESSAGES })).rejects.toThrow("Rate limit");
    const [span] = await server.sent();
    expect(span).toMatchObject({ status: "error", errorMessage: "RateLimitError: 429 Rate limit reached" });
  });

  it("masks personal data in the prompt", async () => {
    const server = setup();
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));
    await client.chat.completions.create({ model: "gpt-5", messages: [{ role: "user", content: "Email jane@example.com" }] });
    const [span] = await server.sent();
    expect(JSON.stringify(span?.input)).toMatch(/Email <email:[a-p]{10}>/);
    expect(span?.attributes?.["pulse.privacy.email"]).toBe(1);
  });

  it("records streams chunk by chunk, handing every chunk through", async () => {
    const server = setup();
    const chunks = [
      { id: "c1", model: "gpt-5", choices: [{ index: 0, delta: { role: "assistant", content: "Pa" } }] },
      { id: "c1", model: "gpt-5", choices: [{ index: 0, delta: { content: "ris." } }] },
      {
        id: "c1",
        model: "gpt-5",
        choices: [{ index: 0, delta: { tool_calls: [{ index: 0, id: "call_1", function: { name: "log", arguments: '{"a":' } }] } }],
      },
      { id: "c1", model: "gpt-5", choices: [{ index: 0, delta: { tool_calls: [{ index: 0, function: { arguments: "1}" } }] }, finish_reason: "tool_calls" }] },
      { id: "c1", model: "gpt-5", choices: [], usage: { prompt_tokens: 9, completion_tokens: 4 } },
    ];
    const client = pulse.wrap(new OpenAI({ chat: () => new FakeStream(chunks) }));
    const stream = await client.chat.completions.create({ model: "gpt-5", messages: MESSAGES, stream: true, stream_options: { include_usage: true } });
    const received: unknown[] = [];
    for await (const chunk of stream as FakeStream<unknown>) {
      received.push(chunk);
    }

    expect(received).toEqual(chunks);
    expect((stream as FakeStream<unknown>).controller).toBeInstanceOf(AbortController);
    const [span] = await server.sent();
    expect(span).toMatchObject({
      inputTokens: 9,
      outputTokens: 4,
      output: { role: "assistant", content: "Paris.", tool_calls: [{ id: "call_1", name: "log", arguments: '{"a":1}' }] },
      attributes: { "pulse.stream": true, "gen_ai.response.finish_reasons": "tool_calls" },
    });
    expect(span?.attributes?.["pulse.time_to_first_token_ms"]).toEqual(expect.any(Number));
    expect(span?.attributes?.["pulse.stream.incomplete"]).toBeUndefined();
  });

  it("marks a stream left early as incomplete", async () => {
    const server = setup();
    const chunks = [1, 2, 3].map((index) => ({ choices: [{ index: 0, delta: { content: `part${index} ` } }] }));
    const client = pulse.wrap(new OpenAI({ chat: () => new FakeStream(chunks) }));
    const stream = (await client.chat.completions.create({ model: "gpt-5", messages: MESSAGES, stream: true })) as FakeStream<unknown>;
    for await (const _ of stream) {
      break;
    }

    const [span] = await server.sent();
    expect(span?.output).toEqual({ role: "assistant", content: "part1 " });
    expect(span?.attributes?.["pulse.stream.incomplete"]).toBe(true);
  });

  it("marks a stream that breaks as failed", async () => {
    const server = setup();
    const chunks = [{ choices: [{ index: 0, delta: { content: "Pa" } }] }, { choices: [] }];
    const client = pulse.wrap(new OpenAI({ chat: () => new FakeStream(chunks, 1) }));
    const stream = (await client.chat.completions.create({ model: "gpt-5", messages: MESSAGES, stream: true })) as FakeStream<unknown>;
    await expect(async () => {
      for await (const _ of stream) {
        // reading
      }
    }).rejects.toThrow("connection reset");
    const [span] = await server.sent();
    expect(span).toMatchObject({ status: "error", errorMessage: "Error: connection reset", output: { content: "Pa" } });
  });
});

describe("wrap: OpenAI responses and embeddings", () => {
  it("records a response", async () => {
    const server = setup();
    const client = pulse.wrap(
      new OpenAI({
        responses: () => ({
          id: "resp_1",
          model: "gpt-5",
          status: "completed",
          output: [
            { type: "reasoning", summary: [] },
            { type: "message", content: [{ type: "output_text", text: "Hello" }] },
            { type: "function_call", call_id: "call_1", name: "lookup", arguments: "{}" },
          ],
          usage: { input_tokens: 5, output_tokens: 7, output_tokens_details: { reasoning_tokens: 3 } },
        }),
      }),
    );
    await client.responses.create({ model: "gpt-5", instructions: "Be brief", input: "Hi" });
    const [span] = await server.sent();
    expect(span).toMatchObject({
      name: "chat gpt-5",
      inputTokens: 5,
      outputTokens: 7,
      input: { instructions: "Be brief", input: "Hi" },
      output: { role: "assistant", content: "Hello", tool_calls: [{ id: "call_1", name: "lookup", arguments: "{}" }] },
      attributes: { "gen_ai.response.finish_reasons": "completed", "pulse.usage.reasoning_tokens": 3 },
    });
  });

  it("records what the prompt cache read and wrote, with the write lifetime", async () => {
    const server = setup();
    const client = pulse.wrap(
      new OpenAI({
        responses: () => ({
          id: "resp_2",
          model: "gpt-5",
          status: "completed",
          output: [],
          usage: {
            input_tokens: 15_000,
            output_tokens: 5,
            input_tokens_details: {
              cached_tokens: 12_000,
              cache_write_tokens: 3_000,
              cache_write_tokens_details: { ttl_30m_tokens: 1_000, ttl_12h_tokens: 2_000 },
            },
          },
        }),
      }),
    );
    await client.responses.create({ model: "gpt-5", input: "Hi" });
    const [span] = await server.sent();
    expect(span?.inputTokens).toBe(15_000); // OpenAI's input count already holds the cached tokens
    expect(span?.attributes).toMatchObject({
      "gen_ai.usage.cache_read.input_tokens": 12_000,
      "gen_ai.usage.cache_creation.input_tokens": 3_000,
      "pulse.usage.cache_creation.long_input_tokens": 2_000,
    });
  });

  it("records a streamed response from its final event", async () => {
    const server = setup();
    const events = [
      { type: "response.output_text.delta", delta: "Hel" },
      { type: "response.output_text.delta", delta: "lo" },
      {
        type: "response.completed",
        response: { model: "gpt-5", status: "completed", output: [{ type: "message", content: [{ type: "output_text", text: "Hello" }] }], usage: { input_tokens: 1, output_tokens: 2 } },
      },
    ];
    const client = pulse.wrap(new OpenAI({ responses: () => new FakeStream(events) }));
    const stream = (await client.responses.create({ model: "gpt-5", input: "Hi", stream: true })) as FakeStream<unknown>;
    for await (const _ of stream) {
      // reading
    }

    const [span] = await server.sent();
    expect(span).toMatchObject({ outputTokens: 2, output: { content: "Hello" } });
  });

  it("records embeddings", async () => {
    const server = setup();
    const client = pulse.wrap(
      new OpenAI({
        embeddings: () => ({ model: "text-embedding-3-small", data: [{ embedding: [0.1, 0.2, 0.3] }, { embedding: [0, 0, 1] }], usage: { prompt_tokens: 6 } }),
      }),
    );
    await client.embeddings.create({ model: "text-embedding-3-small", input: ["a", "b"] });
    const [span] = await server.sent();
    expect(span).toMatchObject({
      name: "embeddings text-embedding-3-small",
      inputTokens: 6,
      input: ["a", "b"],
      attributes: { "pulse.embeddings.count": 2, "pulse.embeddings.dimensions": 3 },
    });
    expect(span?.outputTokens).toBeUndefined();
  });
});

describe("wrap: Anthropic messages", () => {
  it("records a message", async () => {
    const server = setup();
    const client = pulse.wrap(
      new Anthropic({
        messages: () => ({
          id: "msg_1",
          model: "claude-opus-5-5",
          stop_reason: "end_turn",
          content: [
            { type: "thinking", thinking: "..." },
            { type: "text", text: "Paris." },
          ],
          usage: { input_tokens: 30, output_tokens: 4, cache_read_input_tokens: 20, cache_creation_input_tokens: 0 },
        }),
      }),
    );
    await client.messages.create({ model: "claude-opus-5-5", system: "Be brief", messages: MESSAGES, max_tokens: 100 });
    const [span] = await server.sent();
    expect(span).toMatchObject({
      name: "chat claude-opus-5-5",
      provider: "anthropic",
      inputTokens: 50, // 30 uncached + 20 read from the cache
      outputTokens: 4,
      input: { system: "Be brief", messages: MESSAGES },
      output: { role: "assistant", content: "Paris." },
      attributes: {
        "gen_ai.request.max_tokens": 100,
        "gen_ai.response.finish_reasons": "end_turn",
        "gen_ai.usage.cache_read.input_tokens": 20,
        "gen_ai.usage.cache_creation.input_tokens": 0,
      },
    });
    expect(span?.attributes).not.toHaveProperty("pulse.usage.cache_read_tokens");
  });

  it("counts cache writes as input, with their lifetime", async () => {
    const server = setup();
    const client = pulse.wrap(
      new Anthropic({
        messages: () => ({
          id: "msg_3",
          model: "claude-opus-5-5",
          stop_reason: "end_turn",
          content: [{ type: "text", text: "Paris." }],
          usage: {
            input_tokens: 20,
            output_tokens: 4,
            cache_read_input_tokens: 0,
            cache_creation_input_tokens: 3000,
            cache_creation: { ephemeral_5m_input_tokens: 1000, ephemeral_1h_input_tokens: 2000 },
          },
        }),
      }),
    );
    await client.messages.create({ model: "claude-opus-5-5", messages: MESSAGES, max_tokens: 100 });
    const [span] = await server.sent();
    expect(span?.inputTokens).toBe(3020);
    expect(span?.attributes).toMatchObject({
      "gen_ai.usage.cache_read.input_tokens": 0,
      "gen_ai.usage.cache_creation.input_tokens": 3000,
      "pulse.usage.cache_creation.long_input_tokens": 2000,
    });
  });

  it("records a streamed message with a tool call", async () => {
    const server = setup();
    const events = [
      { type: "message_start", message: { id: "msg_2", model: "claude-opus-5-5", usage: { input_tokens: 12, output_tokens: 1 } } },
      { type: "content_block_start", index: 0, content_block: { type: "text", text: "" } },
      { type: "content_block_delta", index: 0, delta: { type: "text_delta", text: "Checking." } },
      { type: "content_block_start", index: 1, content_block: { type: "tool_use", id: "toolu_1", name: "weather", input: {} } },
      { type: "content_block_delta", index: 1, delta: { type: "input_json_delta", partial_json: '{"city":' } },
      { type: "content_block_delta", index: 1, delta: { type: "input_json_delta", partial_json: '"Paris"}' } },
      { type: "message_delta", delta: { stop_reason: "tool_use" }, usage: { output_tokens: 25 } },
      { type: "message_stop" },
    ];
    const client = pulse.wrap(new Anthropic({ messages: () => new FakeStream(events) }));
    const stream = (await client.messages.create({ model: "claude-opus-5-5", messages: MESSAGES, max_tokens: 100, stream: true })) as FakeStream<unknown>;
    for await (const _ of stream) {
      // reading
    }

    const [span] = await server.sent();
    expect(span).toMatchObject({
      inputTokens: 12,
      outputTokens: 25,
      output: { role: "assistant", content: "Checking.", tool_calls: [{ id: "toolu_1", name: "weather", arguments: { city: "Paris" } }] },
      attributes: { "gen_ai.response.finish_reasons": "tool_use", "pulse.stream": true },
    });
  });
});

describe("wrap: the proxy", () => {
  it("nests model calls under the current span", async () => {
    const server = setup();
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));
    await pulse.trace("ticket", async () => client.chat.completions.create({ model: "gpt-5", messages: MESSAGES }));
    const [call, root] = await server.sent();
    expect(call?.parentSpanId).toBe(root?.spanId);
    expect(call?.traceId).toBe(root?.traceId);
  });

  it("behaves like the client for everything else", () => {
    setup();
    const original = new OpenAI();
    const client = pulse.wrap(original);
    expect(client.apiKey).toBe("sk-test");
    expect(client.authHeaders()).toEqual({ Authorization: "Bearer sk-test" });
    expect(client).toBeInstanceOf(OpenAI);
    expect(client.chat.completions.create).toBe(client.chat.completions.create);
    client.baseURL = "https://proxy.example.com";
    expect(original.baseURL).toBe("https://proxy.example.com");
    expect(pulse.wrap(client)).toBe(client);
  });

  it("keeps clients from withOptions() instrumented", async () => {
    const server = setup();
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY })).withOptions({ baseURL: "https://eu.example.com" });
    expect(client.baseURL).toBe("https://eu.example.com");
    await client.chat.completions.create({ model: "gpt-5", messages: MESSAGES });
    expect(await server.sent()).toHaveLength(1);
  });

  it("takes the provider name from the option for compatible clients", async () => {
    const server = setup();
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }), { provider: "Groq" });
    await client.chat.completions.create({ model: "llama-4", messages: MESSAGES });
    const [span] = await server.sent();
    expect(span?.provider).toBe("groq");
  });

  it("returns a client it does not recognise unchanged, with a warning", () => {
    const { warnings } = setup();
    const other = { complete: () => "x" };
    expect(pulse.wrap(other)).toBe(other);
    expect(warnings).toEqual(["pulse: wrap() does not recognise Object; it is returned unchanged"]);
  });

  it("passes calls straight through while Pulse is not sending", async () => {
    pulse.init({ enabled: false });
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));
    const pending = client.chat.completions.create({ model: "gpt-5", messages: MESSAGES });
    expect(pending).toBeInstanceOf(FakeAPIPromise);
    expect(await pending).toBe(CHAT_REPLY);
  });

  it("runs the call even if recording it fails", async () => {
    const server = setup();
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));
    const hostile = {
      get model(): string {
        throw new Error("getter exploded");
      },
    };
    expect(await client.chat.completions.create(hostile as never)).toBe(CHAT_REPLY);
    expect(await server.sent()).toEqual([]);
  });
});
