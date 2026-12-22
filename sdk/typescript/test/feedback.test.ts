import { afterEach, describe, expect, it } from "vitest";
import { BatchExporter } from "../src/exporter.js";
import * as pulse from "../src/index.js";
import type { WireSpan } from "../src/span.js";
import { captureLog, fakeFetch } from "./helpers.js";

const TRACE = "4bf92f3577b34da6a3ce929d0e0e4736";

function setup(options: pulse.PulseOptions = {}) {
  const server = fakeFetch();
  const log = captureLog();
  pulse.init({ apiKey: "pk_test", endpoint: "http://pulse.test", fetch: server.fetch, flushIntervalMs: 60_000, logger: log.logger, ...options });
  return {
    server,
    warnings: log.warnings,
    async sent() {
      expect(await pulse.flush()).toBe(true);
      return server.feedback.requests.map((request) => request.body);
    },
  };
}

afterEach(async () => {
  await pulse.shutdown();
});

describe("feedback", () => {
  it("reaches the feedback endpoint with the key", async () => {
    const pulseServer = setup();
    pulse.feedback(TRACE, "down", { comment: "  It answered another question.\n" });
    pulse.feedback(TRACE.toUpperCase(), "up");
    pulse.feedback(TRACE, "none", { comment: "never mind" });

    expect(await pulseServer.sent()).toEqual([
      { traceId: TRACE, rating: "down", comment: "It answered another question." },
      { traceId: TRACE, rating: "up" },
      { traceId: TRACE, rating: "none" },
    ]);
    const [first] = pulseServer.server.feedback.requests;
    expect(first?.url).toBe("http://pulse.test/v1/feedback");
    expect(first?.headers.Authorization).toBe("Bearer pk_test");
  });

  it("masks a comment before it is cut", async () => {
    const pulseServer = setup();
    // The address crosses the limit: cutting first would leave most of it unmasked.
    pulse.feedback(TRACE, "down", { comment: `${"x".repeat(1_990)} anna.kovalenko@example.com` });
    pulse.feedback(TRACE, "down", { comment: `Write to anna@example.com. ${"y".repeat(100_000)}` });

    const [crossing, long] = (await pulseServer.sent()).map((body) => body.comment ?? "");
    expect(crossing).toHaveLength(2_000);
    expect(crossing).not.toContain("anna");
    expect(crossing?.startsWith(`${"x".repeat(1_990)} <email:`)).toBe(true);
    expect(long).toHaveLength(2_000);
    expect(long?.startsWith("Write to <email:")).toBe(true);
    expect(long?.endsWith("y…")).toBe(true);
  });

  it("sends only the rating without content capture", async () => {
    const pulseServer = setup({ captureContent: false });
    pulse.feedback(TRACE, "down", { comment: "Private words." });

    expect(await pulseServer.sent()).toEqual([{ traceId: TRACE, rating: "down" }]);
  });

  it.each([
    ["evil\nid", "up", "trace id"],
    ["0".repeat(32), "up", "trace id"],
    [`${TRACE}\n`, "up", "trace id"],
    [42, "up", "trace id"],
    [TRACE, "great <script>", "rating"],
    [TRACE, undefined, "rating"],
    [TRACE, ["up"], "rating"],
  ])("warns about a value Pulse cannot use, without repeating it (%j, %j)", async (traceId, rating, warning) => {
    const pulseServer = setup();
    pulse.feedback(traceId as string, rating as pulse.FeedbackRating);

    expect(await pulseServer.sent()).toEqual([]);
    expect(pulseServer.warnings).toHaveLength(1);
    expect(pulseServer.warnings[0]).toContain(warning);
    expect(pulseServer.warnings[0]).not.toMatch(/evil|script|42/);
  });

  it("never cuts a character in half, and repairs one that already is", async () => {
    const pulseServer = setup();
    pulse.feedback(TRACE, "up", { comment: `${"x".repeat(1_998)}👍👍` });
    pulse.feedback(TRACE, "up", { comment: "half \ud83d" });

    expect((await pulseServer.sent()).map((body) => body.comment)).toEqual([`${"x".repeat(1_998)}…`, "half \ufffd"]);
  });

  it("leaves out a comment that is not text", async () => {
    const pulseServer = setup();
    pulse.feedback(TRACE, "up", { comment: { text: "hi" } as unknown as string });
    pulse.feedback(TRACE, "up", { comment: "   " });
    pulse.feedback(TRACE, "up", null as unknown as undefined);

    expect(await pulseServer.sent()).toEqual(Array(3).fill({ traceId: TRACE, rating: "up" }));
    expect(pulseServer.warnings).toHaveLength(1);
  });
});

describe("currentTraceId", () => {
  it("is the id of the trace the answer is made in", async () => {
    const pulseServer = setup();
    expect(pulse.currentTraceId()).toBeUndefined();

    const ids = await pulse.trace("answer_ticket", async () => {
      const outer = pulse.currentTraceId();
      await Promise.resolve();
      return [outer, pulse.span("search", () => pulse.currentTraceId())];
    });

    expect(pulse.currentTraceId()).toBeUndefined();
    await pulse.flush();
    expect(pulseServer.server.spans().map((span) => span.traceId)).toEqual(ids);
  });

  it("is undefined in a trace that is not recorded, and feedback without an id does nothing", async () => {
    const sampledOut = setup({ sampleRate: 0 });
    pulse.trace("sampled out", () => {
      expect(pulse.currentTraceId()).toBeUndefined();
      pulse.feedback(pulse.currentTraceId(), "up");
    });
    expect(await sampledOut.sent()).toEqual([]);

    const off = setup({ enabled: false });
    pulse.trace("off", () => expect(pulse.currentTraceId()).toBeUndefined());
    pulse.feedback(TRACE, "up");
    expect(await off.sent()).toEqual([]);
    expect([...sampledOut.warnings, ...off.warnings]).toEqual([]);
  });
});

describe("the sender", () => {
  const exporter = (fetch: typeof globalThis.fetch, maxRetries = 1) =>
    new BatchExporter({
      url: "http://pulse.test/v1/spans",
      feedbackUrl: "http://pulse.test/v1/feedback",
      apiKey: "pk_test",
      flushIntervalMs: 60_000,
      maxBatchSpans: 1,
      maxQueueSpans: 10,
      maxRetries,
      requestTimeoutMs: 1000,
      shutdownTimeoutMs: 2000,
      fetch,
      random: () => 0,
    });

  it("retries feedback like spans, then drops it", async () => {
    setup();
    const server = fakeFetch();
    const busy = { status: 503, headers: { "Retry-After": "0" } };
    server.feedback.answers = [busy, 204, busy, busy, 400];
    const sender = exporter(server.fetch);
    for (const rating of ["up", "down", "none"] as const) {
      sender.enqueueFeedback({ traceId: TRACE, rating });
    }

    expect(await sender.flush()).toBe(true);
    expect(server.feedback.requests.map((request) => request.body.rating)).toEqual(["up", "up", "down", "down", "none"]);
    expect(sender.droppedFeedback).toBe(2); // one gave up, one was rejected
    expect(sender.dropped).toBe(0);
  });

  it("lets spans and feedback take turns, and bounds the feedback queue", async () => {
    const server = fakeFetch();
    const order: string[] = [];
    let release = () => {};
    const released = new Promise<void>((resolve) => (release = resolve));
    const sender = exporter(async (input, init) => {
      order.push(String(input).split("/").at(-1)!);
      await released;
      return server.fetch(input, init);
    });
    for (let index = 0; index < 3; index++) {
      sender.enqueueFeedback({ traceId: TRACE, rating: "up" });
      sender.enqueue({ spanId: String(index) } as WireSpan);
    }

    for (let index = 0; index < 1_005; index++) {
      sender.enqueueFeedback({ traceId: TRACE, rating: "down" });
    }

    expect(sender.droppedFeedback).toBe(7); // one of the 1,008 was taken with the first batch
    release();
    expect(await sender.flush()).toBe(true);
    expect(order.slice(0, 6)).toEqual(["spans", "feedback", "spans", "feedback", "spans", "feedback"]);
    expect(server.feedback.requests).toHaveLength(1_001);
  });

  it("drops what is left at shutdown", async () => {
    const log = setup();
    const sender = exporter(() => new Promise(() => {}));
    sender.enqueueFeedback({ traceId: TRACE, rating: "up" });
    sender.enqueueFeedback({ traceId: TRACE, rating: "up" });
    await sender.shutdown(20);
    sender.enqueueFeedback({ traceId: TRACE, rating: "up" });

    expect(sender.droppedFeedback).toBe(1);
    expect(log.warnings).toEqual(["pulse: dropped feedback on 1 answers that could not be sent before shutdown"]);
  });
});
