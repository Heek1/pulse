import { afterEach, describe, expect, it, vi } from "vitest";
import * as pulse from "../src/index.js";
import { Span } from "../src/span.js";
import { captureLog, fakeFetch } from "./helpers.js";

function setup(options: pulse.PulseOptions = {}) {
  const server = fakeFetch();
  const log = captureLog();
  pulse.init({ apiKey: "pk_test", fetch: server.fetch, flushIntervalMs: 60_000, logger: log.logger, ...options });
  return {
    ...server,
    warnings: log.warnings,
    async sent() {
      await pulse.flush();
      return server.spans();
    },
  };
}

afterEach(async () => {
  await pulse.shutdown();
});

const tick = () => new Promise((resolve) => setTimeout(resolve, 1));

describe("trace and span", () => {
  it("records a trace with nested spans across await", async () => {
    const server = setup();
    const answer = await pulse.trace(
      { name: "answer_ticket", userRef: "user-42", sessionRef: "s-1", tags: ["support", "support", "beta"], metadata: { plan: "pro" } },
      async (root) => {
        expect(pulse.currentSpan()).toBe(root);
        const docs = await pulse.span({ name: "search", kind: "retrieval" }, async (search) => {
          await tick();
          expect(pulse.currentSpan()).toBe(search);
          search.setOutput(["doc-1"]);
          return 2;
        });
        await pulse.span("format", () => {
          expect(pulse.currentSpan()?.name).toBe("format");
        });
        expect(pulse.currentSpan()).toBe(root);
        return `found ${docs}`;
      },
    );
    expect(answer).toBe("found 2");
    expect(pulse.currentSpan()).toBeUndefined();

    const spans = await server.sent();
    expect(spans.map((span) => span.name)).toEqual(["search", "format", "answer_ticket"]);
    const [search, format, root] = spans as unknown as [Record<string, unknown>, Record<string, unknown>, Record<string, unknown>];
    expect(root).toMatchObject({
      kind: "chain",
      status: "ok",
      trace: { name: "answer_ticket", userRef: "user-42", sessionRef: "s-1", tags: ["support", "beta"], metadata: { plan: "pro" } },
    });
    expect(root.parentSpanId).toBeUndefined();
    expect(search).toMatchObject({ kind: "retrieval", traceId: root.traceId, parentSpanId: root.spanId, output: ["doc-1"] });
    expect(format).toMatchObject({ traceId: root.traceId, parentSpanId: root.spanId });
    expect(format.trace).toBeUndefined();
    expect(Date.parse(String(root.endedAt))).toBeGreaterThanOrEqual(Date.parse(String(root.startedAt)));
    expect(server.requests[0]?.headers).toMatchObject({
      Authorization: "Bearer pk_test",
      "Content-Encoding": "gzip",
      "User-Agent": `pulse-llm-typescript/${pulse.VERSION}`,
    });
    expect(server.requests[0]?.url).toBe("http://localhost:8080/v1/spans");
  });

  it("keeps concurrent traces apart", async () => {
    const server = setup();
    await Promise.all(
      ["a", "b"].map((name) =>
        pulse.trace(name, async () => {
          await tick();
          await pulse.span(`${name}-child`, async () => tick());
        }),
      ),
    );
    const spans = await server.sent();
    const byName = Object.fromEntries(spans.map((span) => [span.name, span]));
    expect(byName["a-child"]?.traceId).toBe(byName.a?.traceId);
    expect(byName["b-child"]?.traceId).toBe(byName.b?.traceId);
    expect(byName.a?.traceId).not.toBe(byName.b?.traceId);
  });

  it("marks a span failed and passes the error on, sync or async", async () => {
    const server = setup();
    expect(() =>
      pulse.trace("sync", () => {
        throw new TypeError("boom");
      }),
    ).toThrow("boom");
    await expect(
      pulse.trace("async", async () => {
        await tick();
        throw new Error("Write to jane@example.com failed");
      }),
    ).rejects.toThrow("jane@example.com");

    const [sync, failed] = await server.sent();
    expect(sync).toMatchObject({ status: "error", errorMessage: "TypeError: boom" });
    // Error messages often quote the input, so Privacy Shield masks them too.
    expect(failed?.errorMessage).toMatch(/^Error: Write to <email:[a-p]{10}> failed$/);
    expect(failed?.attributes).toMatchObject({ "pulse.privacy.email": 1 });
  });

  it("masks the trace's references, tags and metadata", async () => {
    const server = setup();
    pulse.trace({ name: "t", userRef: "jane@example.com", tags: ["jane@example.com"], metadata: { phone: "+44 20 7946 0958" } }, () => 1);
    const [root] = await server.sent();
    expect(root?.trace?.userRef).toMatch(/^<email:[a-p]{10}>$/);
    expect(root?.trace?.tags?.[0]).toBe(root?.trace?.userRef);
    expect(root?.trace?.metadata?.phone).toMatch(/^<phone:[a-p]{10}>$/);
  });

  it("records attributes, model, usage and content", async () => {
    const server = setup();
    pulse.span({ name: "call", kind: "llm" }, (span) => {
      span.setModel("OpenAI", "gpt-5");
      span.setUsage(12, 3);
      span.setAttribute("customer", "acme");
      span.setInput({ prompt: "hi" });
      span.setOutput("hello");
    });
    const [span] = await server.sent();
    expect(span).toMatchObject({
      kind: "llm",
      provider: "openai",
      model: "gpt-5",
      inputTokens: 12,
      outputTokens: 3,
      input: { prompt: "hi" },
      output: "hello",
      attributes: { customer: "acme" },
    });
  });

  it("sends no content when content capture is off", async () => {
    const server = setup({ captureContent: false });
    pulse.span("quiet", (span) => {
      span.setInput("secret prompt");
      span.setOutput("secret answer");
    });
    const [span] = await server.sent();
    expect(span?.input).toBeUndefined();
    expect(span?.output).toBeUndefined();
  });

  it("samples whole traces", async () => {
    const server = setup({ sampleRate: 0 });
    const result = pulse.trace("skipped", () => pulse.span("child", () => "ran"));
    expect(result).toBe("ran");
    expect(await server.sent()).toEqual([]);
    expect(server.requests).toHaveLength(0);
  });

  it("names a span after its function when no name is given", async () => {
    const server = setup();
    pulse.span({ kind: "tool" }, function lookUpOrder() {
      return 1;
    });
    const [span] = await server.sent();
    expect(span?.name).toBe("lookUpOrder");
  });

  it("rejects an unknown span kind", () => {
    setup();
    expect(() => pulse.span({ name: "x", kind: "database" as never }, () => 1)).toThrow(RangeError);
  });

  it("runs the code unchanged and sends nothing without an API key", async () => {
    const log = captureLog();
    const server = fakeFetch();
    pulse.init({ fetch: server.fetch, logger: log.logger });
    expect(await pulse.trace("t", async () => "still works")).toBe("still works");
    await pulse.flush();
    expect(server.requests).toHaveLength(0);
    expect(log.warnings).toEqual(["pulse: no API key (set PULSE_API_KEY); spans will not be sent"]);
  });

  it("refuses to send a key with invisible characters, without logging it", async () => {
    const log = captureLog();
    const server = fakeFetch();
    pulse.init({ apiKey: "pk_te st", fetch: server.fetch, logger: log.logger });
    pulse.trace("t", () => 1);
    await pulse.flush();
    expect(server.requests).toHaveLength(0);
    expect(log.warnings[0]).toContain("spaces or invisible characters");
    expect(log.warnings.join()).not.toContain("pk_te");
  });
});

describe("a package that a bundler copied", () => {
  it("is one Pulse: a copy records with what the other was given", async () => {
    const server = setup();
    vi.resetModules();
    const copy = await import("../src/index.js");
    expect(copy.trace).not.toBe(pulse.trace);

    await copy.trace("ticket", () => copy.prompt("support", () => pulse.span({ name: "ask", kind: "llm" }, async () => pulse.span("inner", () => 1))));

    const [inner, ask, ticket] = await server.sent();
    expect([inner!.name, ask!.name, ticket!.name]).toEqual(["inner", "ask", "ticket"]);
    expect([inner!.parentSpanId, ask!.parentSpanId]).toEqual([ask!.spanId, ticket!.spanId]);
    expect(ask!.attributes).toEqual({ "gen_ai.prompt.name": "support" });
    const error = new pulse.BudgetExceeded({ provider: "openai", model: "gpt-5", period: "day", spentUsd: 5, limitUsd: 5 });
    expect(error).toBeInstanceOf(copy.BudgetExceeded);
    expect(new Error("BudgetExceeded")).not.toBeInstanceOf(pulse.BudgetExceeded);
  });
});

describe("Span.toWire", () => {
  it("keeps values inside the ingest contract", () => {
    const span = new Span("a".repeat(32), "b".repeat(16), null, "chain", `  ${"n".repeat(300)}`, Date.now(), true, true);
    span.endedAt = span.startedAt - 1000; // a clock that went backwards
    span.setUsage(-5, 2.5);
    span.setModel("open ai", "gpt\u00005");
    const wire = span.toWire();
    expect(wire.name).toHaveLength(256);
    expect(wire.endedAt).toBe(wire.startedAt);
    expect(wire.inputTokens).toBeUndefined();
    expect(wire.outputTokens).toBeUndefined();
    expect(wire.provider).toBe("open-ai");
    expect(wire.model).toBe("gpt-5");
    expect(Object.keys(wire)).not.toContain("errorMessage");
  });
});
