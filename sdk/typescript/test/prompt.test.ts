import { afterEach, describe, expect, it } from "vitest";
import * as pulse from "../src/index.js";
import { currentPrompt } from "../src/prompt.js";
import type { WireSpan } from "../src/span.js";
import { OpenAI } from "./fakes.js";
import { captureLog, fakeFetch } from "./helpers.js";

function setup() {
  const server = fakeFetch();
  const log = captureLog();
  pulse.init({ apiKey: "pk_test", fetch: server.fetch, flushIntervalMs: 60_000, logger: log.logger });
  return {
    warnings: log.warnings,
    async sent(): Promise<Record<string, WireSpan>> {
      await pulse.flush();
      return Object.fromEntries(server.spans().map((span) => [span.name, span]));
    },
  };
}

afterEach(async () => {
  await pulse.shutdown();
});

const tick = () => new Promise((resolve) => setTimeout(resolve, 1));

function promptOf(span: WireSpan | undefined): [unknown, unknown] {
  const attributes = (span?.attributes ?? {}) as Record<string, unknown>;
  return [attributes["gen_ai.prompt.name"], attributes["gen_ai.prompt.version"]];
}

const CHAT_REPLY = {
  id: "chatcmpl-1",
  model: "gpt-5-2026-08-07",
  choices: [{ index: 0, finish_reason: "stop", message: { role: "assistant", content: "Paris." } }],
  usage: { prompt_tokens: 20, completion_tokens: 2 },
};

describe("prompt", () => {
  it("marks wrapped model calls with the prompt's name and version, and nothing around them", async () => {
    const server = setup();
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));

    const reply = await pulse.trace("support", () =>
      pulse.prompt({ name: "answer_ticket", version: "4" }, () =>
        client.chat.completions.create({ model: "gpt-5", messages: [{ role: "user", content: "Capital of France?" }] }),
      ),
    );

    expect(reply).toBe(CHAT_REPLY);
    const spans = await server.sent();
    expect(promptOf(spans["chat gpt-5"])).toEqual(["answer_ticket", "4"]);
    expect(promptOf(spans.support)).toEqual([undefined, undefined]);
  });

  it("marks only llm spans", async () => {
    const server = setup();

    pulse.prompt("answer_ticket", () => {
      pulse.span({ name: "search", kind: "retrieval" }, () => undefined);
      pulse.span({ name: "own call", kind: "llm" }, () => undefined);
    });

    const spans = await server.sent();
    expect(promptOf(spans.search)).toEqual([undefined, undefined]);
    expect(promptOf(spans["own call"])).toEqual(["answer_ticket", undefined]);
  });

  it("follows await, lets the innermost block win, and restores the outer one", async () => {
    const server = setup();

    await pulse.prompt({ name: "answer_ticket", version: "4" }, async () => {
      await Promise.all([
        pulse.prompt({ name: "classify_ticket", version: 2 }, async () => {
          await tick();
          pulse.span({ name: "classify", kind: "llm" }, () => undefined);
        }),
        (async () => {
          await tick();
          pulse.span({ name: "answer", kind: "llm" }, () => undefined);
        })(),
      ]);
      expect(currentPrompt()).toEqual({ name: "answer_ticket", version: "4" });
    });
    pulse.span({ name: "after", kind: "llm" }, () => undefined);

    const spans = await server.sent();
    expect(promptOf(spans.classify)).toEqual(["classify_ticket", "2"]);
    expect(promptOf(spans.answer)).toEqual(["answer_ticket", "4"]);
    expect(promptOf(spans.after)).toEqual([undefined, undefined]);
    expect(currentPrompt()).toBeUndefined();
  });

  it("trims labels and keeps them at their limits", async () => {
    const server = setup();

    pulse.prompt({ name: "  answer_ticket ", version: " 2026-12-18 " }, () => pulse.span({ name: "trimmed", kind: "llm" }, () => undefined));
    pulse.prompt({ name: "n".repeat(128), version: "v".repeat(64) }, () => pulse.span({ name: "long", kind: "llm" }, () => undefined));

    const spans = await server.sent();
    expect(promptOf(spans.trimmed)).toEqual(["answer_ticket", "2026-12-18"]);
    expect(promptOf(spans.long)).toEqual(["n".repeat(128), "v".repeat(64)]);
  });

  it.each(["", "line\nbreak", "v".repeat(65), -1, 1.5, Number.NaN, true])("leaves out an unusable version (%j) with a warning", async (version) => {
    const server = setup();

    pulse.prompt({ name: "answer_ticket", version: version as string }, () => pulse.span({ name: "call", kind: "llm" }, () => undefined));

    const spans = await server.sent();
    expect(promptOf(spans.call)).toEqual(["answer_ticket", undefined]);
    expect(server.warnings.join("\n")).toContain("prompt version");
  });

  it.each(["", "   ", "tab\there", "n".repeat(129), 7, null])("records no prompt for an unusable name (%j) and keeps the outer one", async (name) => {
    const server = setup();

    pulse.prompt({ name: "answer_ticket", version: "4" }, () =>
      pulse.prompt({ name: name as string, version: "9" }, () => pulse.span({ name: "call", kind: "llm" }, () => undefined)),
    );

    const spans = await server.sent();
    expect(promptOf(spans.call)).toEqual(["answer_ticket", "4"]);
    expect(server.warnings.join("\n")).toContain("prompt name");
  });

  it("returns what the function returns and passes its errors on", async () => {
    setup();

    expect(pulse.prompt("answer_ticket", () => 42)).toBe(42);
    await expect(pulse.prompt("answer_ticket", async () => "done")).resolves.toBe("done");
    expect(() =>
      pulse.prompt("answer_ticket", () => {
        throw new Error("boom");
      }),
    ).toThrow("boom");
  });

  it("costs nothing without a key", () => {
    pulse.init({ enabled: false });

    const attributes = pulse.prompt({ name: "answer_ticket", version: "4" }, () =>
      pulse.span({ name: "call", kind: "llm" }, (span) => ({ ...span.attributes })),
    );

    expect(attributes).toEqual({ "gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": "4" });
  });
});
