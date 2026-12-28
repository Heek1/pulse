/** Stands in for a model, so that the example runs without a provider's key. */
import type { LanguageModel } from "ai";
import { MockLanguageModelV4, simulateReadableStream } from "ai/test";

type Options = NonNullable<ConstructorParameters<typeof MockLanguageModelV4>[0]>;
type Stream = Extract<NonNullable<Options["doStream"]>, (...args: never[]) => unknown>;
type Part = Awaited<ReturnType<Stream>>["stream"] extends ReadableStream<infer T> ? T : never;

/** Asks for order 1042, then says when it arrives. */
export function scriptedModel(): LanguageModel {
  return new MockLanguageModelV4({
    provider: "openai.responses",
    modelId: "gpt-5-mini",
    doStream: async ({ prompt }) => {
      const found = prompt.some((message) => message.role === "tool");
      const parts: Part[] = found
        ? [
            { type: "text-start", id: "1" },
            ...["Order 1042 ", "has shipped ", "and arrives tomorrow."].map((delta) => ({ type: "text-delta" as const, id: "1", delta })),
            { type: "text-end", id: "1" },
            finish("stop", 164, 14),
          ]
        : [{ type: "tool-call", toolCallId: "call-1", toolName: "getOrder", input: '{"number":1042}' }, finish("tool-calls", 121, 18)];
      return { stream: simulateReadableStream({ chunks: parts, initialDelayInMs: 300, chunkDelayInMs: 60 }) };
    },
  });
}

function finish(reason: "stop" | "tool-calls", input: number, output: number): Part {
  return {
    type: "finish",
    finishReason: { unified: reason, raw: reason },
    usage: {
      inputTokens: { total: input, noCache: input, cacheRead: 0, cacheWrite: 0 },
      outputTokens: { total: output, text: output, reasoning: 0 },
    },
  };
}
