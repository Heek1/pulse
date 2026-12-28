/**
 * A support agent on the Vercel AI SDK, recorded by Pulse.
 *
 *   PULSE_API_KEY=pk_... node main.ts "Where is order 1042?"
 */
import { isStepCount, registerTelemetry, streamText, tool } from "ai";
import * as pulse from "pulse-llm";
import { pulseTelemetry } from "pulse-llm/ai-sdk";
import { z } from "zod";
import { scriptedModel } from "./model.ts";

pulse.init(); // reads PULSE_API_KEY, and PULSE_ENDPOINT if Pulse is not on localhost:8080
registerTelemetry(pulseTelemetry());

const getOrder = tool({
  description: "Find an order by its number.",
  inputSchema: z.object({ number: z.number() }),
  // Your own steps inside a tool are recorded under it.
  execute: ({ number }) =>
    pulse.span({ name: "query orders", kind: "retrieval" }, async () => ({ number, state: "shipped", arrives: "tomorrow" })),
});

const question = process.argv[2] ?? "Where is order 1042? Write to jane@example.com";

const answer = streamText({
  model: scriptedModel(), // yours goes here, for example openai("gpt-5-mini") from @ai-sdk/openai
  instructions: "You answer questions about orders in one sentence.",
  prompt: question,
  tools: { getOrder },
  stopWhen: isStepCount(5),
  runtimeContext: { userId: "user-42", chatId: "chat-7" },
  telemetry: { functionId: "answer_ticket", includeRuntimeContext: { userId: true, chatId: true } },
});

for await (const text of answer.textStream) {
  process.stdout.write(text);
}

console.log();
await pulse.shutdown(); // sends what is still queued
