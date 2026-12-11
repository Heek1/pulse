import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { afterEach, describe, expect, it, vi } from "vitest";
import { BudgetExceeded, Guard, parseGuardState } from "../src/guard.js";
import * as pulse from "../src/index.js";
import { setLogger } from "../src/log.js";
import type { WireSpan } from "../src/span.js";
import { VERSION } from "../src/version.js";
import { Anthropic, GoogleGenAI, OpenAI } from "./fakes.js";
import { captureLog, fakeFetch, type GuardAnswer } from "./helpers.js";

const DOWNGRADES = [
  { provider: "openai", from: "gpt-4.1", to: "gpt-4.1-mini" },
  { provider: "anthropic", from: "claude-sonnet-4-5", to: "claude-haiku-4-5" },
  { provider: "google", from: "gemini-2.5-pro", to: "gemini-2.5-flash" },
];

function exceeded(policy: string, extra: Record<string, unknown> = {}) {
  return {
    active: true,
    state: "exceeded",
    period: "day",
    policy,
    spentUsd: 25.37,
    limitUsd: 25,
    downgrades: DOWNGRADES,
    evaluatedAt: "2026-12-11T12:00:30+00:00",
    refreshSeconds: 30,
    ...extra,
  };
}

/** A guard with a fake fetch that gives the answers in turn (the last one repeats) and a clock the test moves. */
function guardWith(answers: GuardAnswer[], onError: "open" | "closed" = "open") {
  let now = 1_000;
  const requests: Array<{ url: string; init: RequestInit | undefined }> = [];
  const fetch: typeof globalThis.fetch = async (input, init) => {
    requests.push({ url: String(input), init });
    const answer = answers[Math.min(requests.length - 1, answers.length - 1)]!;
    if (answer instanceof Error) {
      throw answer;
    }

    const body = typeof answer.body === "string" ? answer.body : JSON.stringify(answer.body ?? {});
    return new Response(body, { status: answer.status });
  };
  const guard = new Guard({ url: "https://pulse.example.com/v1/guard", apiKey: "pk_test", onError, timeoutMs: 1_000, fetch, now: () => now });
  return {
    guard,
    requests,
    advance(ms: number) {
      now += ms;
    },
  };
}

function listen(handler: Parameters<typeof createServer>[1]): Promise<Server> {
  return new Promise((resolve) => {
    const server = createServer(handler);
    server.listen(0, "127.0.0.1", () => resolve(server));
  });
}

function captured() {
  const log = captureLog();
  setLogger(log.logger);
  return log.warnings;
}

afterEach(async () => {
  setLogger(undefined);
  await pulse.shutdown();
});

describe("Budget Guard: the state", () => {
  it("is read leniently: unknown fields are ignored and odd values fall back", () => {
    const state = parseGuardState(
      JSON.stringify({
        ...exceeded("downgrade"),
        downgrades: [...DOWNGRADES.slice(0, 1), { provider: "openai", from: 4 }, "gpt-5", null],
        surprise: { nested: true },
        refreshSeconds: 1,
      }),
    );
    expect(state).toMatchObject({
      active: true,
      state: "exceeded",
      period: "day",
      policy: "downgrade",
      spentUsd: 25.37,
      limitUsd: 25,
      downgrades: DOWNGRADES.slice(0, 1),
      refreshSeconds: 5,
    });
    expect(parseGuardState(JSON.stringify({ active: false, refreshSeconds: 9_999 }))).toMatchObject({ active: false, state: "ok", refreshSeconds: 300 });
    expect(parseGuardState(JSON.stringify({ active: true, refreshSeconds: "soon", spentUsd: "1" }))).toMatchObject({ refreshSeconds: 30, spentUsd: null });
    for (const body of ["not json", "[]", "null", '{"active":"yes"}', "{}"]) {
      expect(parseGuardState(body)).toBeNull();
    }
  });

  it("is requested with the project key, from the guard URL", async () => {
    const { guard, requests } = guardWith([{ status: 200, body: { active: false } }]);
    expect(await guard.refresh()).toBe(true);
    expect(requests[0]!.url).toBe("https://pulse.example.com/v1/guard");
    expect(requests[0]!.init).toMatchObject({
      method: "GET",
      headers: { Authorization: "Bearer pk_test", Accept: "application/json", "User-Agent": `pulse-llm-typescript/${VERSION}` },
    });
  });

  it("is fetched with node:http when no fetch is given, from a local server", async () => {
    let seen: Record<string, string | string[] | undefined> = {};
    const server = await listen((request, response) => {
      seen = request.headers;
      const body = request.url === "/big/v1/guard" ? JSON.stringify({ active: true, padding: "x".repeat(70_000) }) : JSON.stringify(exceeded("block"));
      response.writeHead(request.url === "/refused/v1/guard" ? 401 : 200, { "Content-Type": "application/json" }).end(body);
    });
    const base = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
    try {
      const guard = new Guard({ url: `${base}/v1/guard`, apiKey: "pk_test", onError: "open", timeoutMs: 1_000 });
      expect(await guard.refresh()).toBe(true);
      expect(guard.state).toMatchObject({ active: true, state: "exceeded", policy: "block" });
      expect(seen).toMatchObject({ authorization: "Bearer pk_test", "user-agent": `pulse-llm-typescript/${VERSION}` });

      const big = new Guard({ url: `${base}/big/v1/guard`, apiKey: "pk_test", onError: "open", timeoutMs: 1_000 });
      expect(await big.refresh()).toBe(false);

      const warnings = captured();
      const refused = new Guard({ url: `${base}/refused/v1/guard`, apiKey: "pk_test", onError: "open", timeoutMs: 1_000 });
      expect(await refused.refresh()).toBe(false);
      expect(warnings).toEqual(["pulse: Pulse refused the API key when reading the budget guard state (HTTP 401)"]);
    } finally {
      server.close();
    }
  });

  it("gives up on a server that does not answer within the timeout", async () => {
    const server = await listen(() => {
      // never answers
    });
    try {
      const url = `http://127.0.0.1:${(server.address() as AddressInfo).port}/v1/guard`;
      const guard = new Guard({ url, apiKey: "pk_test", onError: "open", timeoutMs: 100 });
      const started = performance.now();
      expect(await guard.refresh()).toBe(false);
      expect(performance.now() - started).toBeLessThan(2_000);
    } finally {
      server.closeAllConnections();
      server.close();
    }
  });

  it("is not trusted when the body is larger than 64 KiB", async () => {
    const { guard } = guardWith([{ status: 200, body: JSON.stringify({ ...exceeded("block"), padding: "x".repeat(70_000) }) }]);
    expect(await guard.refresh()).toBe(false);
    expect(guard.state).toBeNull();
  });
});

describe("Budget Guard: decisions", () => {
  it("applies nothing before the first answer, or while the budget holds", async () => {
    const { guard } = guardWith([{ status: 200, body: { active: true, state: "nearing", policy: "block", period: "month" } }]);
    expect(guard.decide("openai", "gpt-4.1")).toBeNull();
    await guard.refresh();
    expect(guard.decide("openai", "gpt-4.1")).toBeNull();
  });

  it("blocks with a clear error the app can catch", async () => {
    const { guard } = guardWith([{ status: 200, body: exceeded("block") }]);
    await guard.refresh();
    const decision = guard.decide("openai", "gpt-4.1");
    expect(decision).toMatchObject({ action: "block", reason: "exceeded", period: "day" });
    const error = decision!.error!;
    expect(error).toBeInstanceOf(BudgetExceeded);
    expect(error).toBeInstanceOf(Error);
    expect(error.name).toBe("BudgetExceeded");
    expect(error.message).toBe("Pulse Budget Guard: the daily budget of $25.00 is used up ($25.37 spent), so openai/gpt-4.1 was not called.");
    expect(error).toMatchObject({ provider: "openai", model: "gpt-4.1", period: "day", spentUsd: 25.37, limitUsd: 25, unreachable: false });

    const monthly = guardWith([{ status: 200, body: exceeded("block", { period: "month", spentUsd: 1_520.5, limitUsd: 1_500 }) }]);
    await monthly.guard.refresh();
    expect(monthly.guard.decide("anthropic", null)!.error!.message).toBe(
      "Pulse Budget Guard: the monthly budget of $1,500.00 is used up ($1,520.50 spent), so anthropic was not called.",
    );
  });

  it.each([
    ["openai", "gpt-4.1", "gpt-4.1-mini"],
    ["openai", "gpt-4.1-2025-04-14", "gpt-4.1-mini"],
    ["anthropic", "claude-sonnet-4-5-20250929", "claude-haiku-4-5"],
    ["google", "gemini-2.5-pro", "gemini-2.5-flash"],
    ["google", "models/gemini-2.5-pro", "models/gemini-2.5-flash"],
  ])("downgrades %s/%s to the paired cheaper model", async (provider, model, cheaper) => {
    const warnings = captured();
    const { guard } = guardWith([{ status: 200, body: exceeded("downgrade") }]);
    await guard.refresh();
    expect(guard.decide(provider, model)).toEqual({
      action: "downgrade",
      reason: "exceeded",
      period: "day",
      model: cheaper,
      requestedModel: model,
    });
    expect(warnings).toEqual([`pulse: the daily budget of $25.00 is used up; calling ${provider}/${cheaper} instead of ${model}`]);
  });

  it.each([
    ["openai", "gpt-5"],
    ["groq", "gpt-4.1"],
    ["openai", null],
  ])("only warns about %s/%s, which has no pair", async (provider, model) => {
    const warnings = captured();
    const { guard } = guardWith([{ status: 200, body: exceeded("downgrade") }]);
    await guard.refresh();
    expect(guard.decide(provider, model)).toEqual({ action: "warn", reason: "exceeded", period: "day" });
    expect(warnings).toEqual(["pulse: the daily budget of $25.00 is used up; calls continue"]);
  });

  it("logs the same warning at most once a minute", async () => {
    const warnings = captured();
    const { guard, advance } = guardWith([{ status: 200, body: exceeded("warn", { refreshSeconds: 300 }) }]);
    await guard.refresh();
    for (let call = 0; call < 5; call++) {
      expect(guard.decide("openai", "gpt-4.1")?.action).toBe("warn");
    }

    expect(warnings).toHaveLength(1);
    advance(59_000);
    guard.decide("openai", "gpt-4.1");
    expect(warnings).toHaveLength(1);
    advance(2_000);
    guard.decide("openai", "gpt-4.1");
    expect(warnings).toHaveLength(2);
  });
});

describe("Budget Guard: when Pulse cannot be reached", () => {
  it("fails open by default, even once the last answer is out of date", async () => {
    const never = guardWith([new Error("ECONNREFUSED")]);
    expect(await never.guard.refresh()).toBe(false);
    expect(never.guard.decide("openai", "gpt-4.1")).toBeNull();

    const later = guardWith([{ status: 200, body: exceeded("block") }, new Error("ECONNREFUSED")]);
    await later.guard.refresh();
    expect(later.guard.decide("openai", "gpt-4.1")?.action).toBe("block");
    later.advance(91_000); // three refresh intervals and a second
    await later.guard.refresh();
    expect(later.guard.decide("openai", "gpt-4.1")).toBeNull();
  });

  it('with guardOnError "closed", counts as a used-up budget', async () => {
    const never = guardWith([{ status: 503 }], "closed");
    expect(never.guard.decide("openai", "gpt-4.1")).toBeNull(); // not asked yet
    await never.guard.refresh();
    const blocked = never.guard.decide("openai", "gpt-4.1");
    expect(blocked).toMatchObject({ action: "block", reason: "unreachable", period: null });
    expect(blocked!.error!.message).toBe('Pulse Budget Guard: Pulse could not be reached and guardOnError is "closed", so openai/gpt-4.1 was not called.');
    expect(blocked!.error!.unreachable).toBe(true);

    const warnings = captured();
    const seen = guardWith([{ status: 200, body: exceeded("downgrade", { state: "ok" }) }, new Error("timeout")], "closed");
    await seen.guard.refresh();
    expect(seen.guard.decide("openai", "gpt-4.1")).toBeNull(); // within budget
    seen.advance(91_000);
    await seen.guard.refresh();
    expect(seen.guard.decide("openai", "gpt-4.1")).toEqual({
      action: "downgrade",
      reason: "unreachable",
      period: null,
      model: "gpt-4.1-mini",
      requestedModel: "gpt-4.1",
    });
    expect(warnings).toEqual(['pulse: Pulse cannot be reached and guardOnError is "closed"; calling openai/gpt-4.1-mini instead of gpt-4.1']);
  });

  it("reports a refused key once", async () => {
    const warnings = captured();
    const { guard } = guardWith([{ status: 401 }]);
    await guard.refresh();
    await guard.refresh();
    expect(warnings).toEqual(["pulse: Pulse refused the API key when reading the budget guard state (HTTP 401)"]);
  });

  it("refreshes in the background from the start, and stops", async () => {
    const { guard, requests } = guardWith([{ status: 200, body: exceeded("warn") }]);
    guard.start();
    guard.start();
    await vi.waitFor(() => expect(guard.state).not.toBeNull());
    expect(requests).toHaveLength(1);
    guard.stop();
  });
});

describe("Budget Guard: wrapped calls", () => {
  const CHAT_REPLY = {
    id: "chatcmpl-1",
    model: "gpt-4.1",
    choices: [{ index: 0, finish_reason: "stop", message: { role: "assistant", content: "Paris." } }],
    usage: { prompt_tokens: 20, completion_tokens: 2 },
  };
  const MESSAGES = [{ role: "user", content: "Capital of France?" }];

  async function guarded(answer: GuardAnswer, options: pulse.PulseOptions = {}) {
    const server = fakeFetch();
    server.guard.answer = answer;
    const log = captureLog();
    const client = pulse.init({ apiKey: "pk_test", fetch: server.fetch, flushIntervalMs: 60_000, logger: log.logger, ...options });
    await vi.waitFor(() => expect(client.guard?.state).not.toBeNull());
    return {
      warnings: log.warnings,
      guardRequests: server.guard.requests,
      async sent(): Promise<WireSpan[]> {
        await pulse.flush();
        return server.spans();
      },
    };
  }

  it("never sends a blocked call to the provider, and records it as failed", async () => {
    const server = await guarded({ status: 200, body: exceeded("block") });
    const openai = new OpenAI({ chat: () => CHAT_REPLY });
    const client = pulse.wrap(openai);
    const pending = client.chat.completions.create({ model: "gpt-4.1", messages: MESSAGES });
    await expect(pending).rejects.toBeInstanceOf(pulse.BudgetExceeded);
    await expect(client.chat.completions.create({ model: "gpt-4.1", messages: MESSAGES, stream: true })).rejects.toThrow(
      "the daily budget of $25.00 is used up",
    );
    expect(openai.chat.completions.calls).toEqual([]);

    const spans = await server.sent();
    expect(spans).toHaveLength(2);
    expect(spans[0]).toMatchObject({
      kind: "llm",
      provider: "openai",
      model: "gpt-4.1",
      status: "error",
      errorMessage: expect.stringContaining("Pulse Budget Guard"),
      attributes: { "pulse.guard.action": "block", "pulse.guard.reason": "exceeded", "pulse.guard.period": "day" },
    });
  });

  it("sends a downgraded call to the cheaper model", async () => {
    const server = await guarded({ status: 200, body: exceeded("downgrade") });
    const anthropic = new Anthropic({
      messages: (body) => ({ id: "msg_1", model: body.model, content: [{ type: "text", text: "Paris." }], usage: { input_tokens: 9, output_tokens: 2 } }),
    });
    const client = pulse.wrap(anthropic);
    const reply = (await client.messages.create({ model: "claude-sonnet-4-5-20250929", max_tokens: 50, messages: MESSAGES })) as { model: string };
    expect(reply.model).toBe("claude-haiku-4-5");
    expect(anthropic.messages.calls[0]).toMatchObject({ model: "claude-haiku-4-5", max_tokens: 50, messages: MESSAGES });

    const [span] = await server.sent();
    expect(span).toMatchObject({
      name: "chat claude-haiku-4-5",
      model: "claude-haiku-4-5",
      status: "ok",
      attributes: {
        "pulse.guard.action": "downgrade",
        "pulse.guard.reason": "exceeded",
        "pulse.guard.period": "day",
        "pulse.guard.requested_model": "claude-sonnet-4-5-20250929",
      },
    });
    expect(server.warnings).toEqual([
      "pulse: the daily budget of $25.00 is used up; calling anthropic/claude-haiku-4-5 instead of claude-sonnet-4-5-20250929",
    ]);
  });

  it("sends a downgraded Gemini call to the cheaper model, keeping its models/ prefix", async () => {
    const server = await guarded({ status: 200, body: exceeded("downgrade") });
    const ai = new GoogleGenAI({ generateStream: () => [{ candidates: [{ finishReason: "STOP", content: { parts: [{ text: "Paris." }] } }] }] });
    const client = pulse.wrap(ai);
    for await (const _ of await client.models.generateContentStream({ model: "models/gemini-2.5-pro", contents: "Capital of France?" })) {
      // reading
    }

    expect(ai.models.calls[0]).toEqual({ model: "models/gemini-2.5-flash", contents: "Capital of France?" });
    const [span] = await server.sent();
    expect(span).toMatchObject({
      provider: "google",
      model: "models/gemini-2.5-flash",
      attributes: { "pulse.guard.action": "downgrade", "pulse.guard.requested_model": "models/gemini-2.5-pro" },
    });
  });

  it("runs a warned call and marks it", async () => {
    const server = await guarded({ status: 200, body: exceeded("warn") });
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));
    expect(await client.chat.completions.create({ model: "gpt-4.1", messages: MESSAGES })).toBe(CHAT_REPLY);
    const [span] = await server.sent();
    expect(span).toMatchObject({ status: "ok", attributes: { "pulse.guard.action": "warn", "pulse.guard.reason": "exceeded" } });
    expect(server.warnings).toEqual(["pulse: the daily budget of $25.00 is used up; calls continue"]);
  });

  it("leaves a call within budget untouched", async () => {
    const server = await guarded({ status: 200, body: { ...exceeded("block"), state: "nearing" } });
    const client = pulse.wrap(new OpenAI({ chat: () => CHAT_REPLY }));
    expect(await client.chat.completions.create({ model: "gpt-4.1", messages: MESSAGES })).toBe(CHAT_REPLY);
    const [span] = await server.sent();
    expect(Object.keys(span!.attributes ?? {}).filter((key) => key.startsWith("pulse.guard"))).toEqual([]);
    expect(server.warnings).toEqual([]);
    expect(server.guardRequests[0]!.url).toBe("http://localhost:8080/v1/guard");
  });

  it("is off without a key, when turned off, or when the SDK is disabled", () => {
    expect(pulse.init({ logger: captureLog().logger }).guard).toBeNull();
    expect(pulse.init({ apiKey: "pk_test", guard: false }).guard).toBeNull();
    expect(pulse.init({ apiKey: "pk_test", enabled: false }).guard).toBeNull();
  });
});

describe("Budget Guard: configuration", () => {
  it("comes from options or PULSE_GUARD and PULSE_GUARD_ON_ERROR", async () => {
    const { resolveConfig } = await import("../src/config.js");
    expect(resolveConfig({}, {})).toMatchObject({ guard: true, guardOnError: "open" });
    expect(resolveConfig({}, { PULSE_GUARD: "false", PULSE_GUARD_ON_ERROR: " Closed " })).toMatchObject({ guard: false, guardOnError: "closed" });
    expect(resolveConfig({ guard: true, guardOnError: "open" }, { PULSE_GUARD: "0", PULSE_GUARD_ON_ERROR: "closed" })).toMatchObject({
      guard: true,
      guardOnError: "open",
    });
    expect(() => resolveConfig({}, { PULSE_GUARD_ON_ERROR: "shut" })).toThrow(RangeError);
    expect(() => resolveConfig({ guardOnError: "maybe" as "open" }, {})).toThrow(RangeError);
  });
});
