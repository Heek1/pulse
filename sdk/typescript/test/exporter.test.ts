import { afterEach, describe, expect, it } from "vitest";
import { BatchExporter, type ExporterOptions } from "../src/exporter.js";
import { setLogger } from "../src/log.js";
import type { WireSpan } from "../src/span.js";
import { captureLog, fakeFetch } from "./helpers.js";

function exporter(fetch: typeof globalThis.fetch, options: Partial<ExporterOptions> = {}) {
  return new BatchExporter({
    url: "http://pulse.test/v1/spans",
    feedbackUrl: "http://pulse.test/v1/feedback",
    apiKey: "pk_test",
    flushIntervalMs: 60_000,
    maxBatchSpans: 100,
    maxQueueSpans: 10_000,
    maxRetries: 3,
    requestTimeoutMs: 1000,
    shutdownTimeoutMs: 2000,
    fetch,
    random: () => 0,
    ...options,
  });
}

const span = (name: string, extra: Partial<WireSpan> = {}): WireSpan => ({
  traceId: "a".repeat(32),
  spanId: "b".repeat(16),
  kind: "chain",
  name,
  startedAt: "2026-12-07T10:00:00.000Z",
  endedAt: "2026-12-07T10:00:01.000Z",
  status: "ok",
  ...extra,
});

function warnings() {
  const log = captureLog();
  setLogger(log.logger);
  return log.warnings;
}

afterEach(() => setLogger(undefined));

describe("BatchExporter", () => {
  it("sends full batches at once and the rest on flush", async () => {
    const server = fakeFetch();
    const sender = exporter(server.fetch, { maxBatchSpans: 2 });
    sender.enqueue(span("1"));
    sender.enqueue(span("2"));
    sender.enqueue(span("3"));
    expect(await sender.flush()).toBe(true);
    expect(server.requests.map((request) => request.spans.map((item) => item.name))).toEqual([["1", "2"], ["3"]]);
    expect(sender.sent).toBe(3);
    expect(sender.dropped).toBe(0);
  });

  it("retries 429 and 5xx, honouring Retry-After", async () => {
    const server = fakeFetch({ status: 429, headers: { "Retry-After": "0" } }, { status: 503, headers: { "Retry-After": "0" } }, 202);
    const sender = exporter(server.fetch);
    sender.enqueue(span("x"));
    await sender.flush();
    expect(server.requests).toHaveLength(3);
    expect(sender.sent).toBe(1);
  });

  it("retries network errors with backoff", async () => {
    const server = fakeFetch(new TypeError("fetch failed"), 202);
    const sender = exporter(server.fetch);
    sender.enqueue(span("x"));
    const started = performance.now();
    await sender.flush();
    expect(server.requests).toHaveLength(2);
    expect(performance.now() - started).toBeGreaterThanOrEqual(240); // 500 ms × (0.5 + 0 / 2)
    expect(sender.sent).toBe(1);
  });

  it("drops a batch the API rejects, without retrying", async () => {
    const log = warnings();
    const server = fakeFetch(401);
    const sender = exporter(server.fetch);
    sender.enqueue(span("x"));
    await sender.flush();
    expect(server.requests).toHaveLength(1);
    expect(sender.dropped).toBe(1);
    expect(log).toEqual(["pulse: Pulse rejected 1 spans with HTTP 401 (check the API key); not retrying"]);
  });

  it("gives up after the last retry", async () => {
    const log = warnings();
    const server = fakeFetch({ status: 500, headers: { "Retry-After": "0" } });
    const sender = exporter(server.fetch, { maxRetries: 2 });
    sender.enqueue(span("x"));
    await sender.flush();
    expect(server.requests).toHaveLength(3);
    expect(sender.dropped).toBe(1);
    expect(log).toEqual(["pulse: dropped 1 spans after 3 attempts"]);
  });

  it("splits a batch whose body would pass 1 MiB", async () => {
    const server = fakeFetch();
    const sender = exporter(server.fetch);
    for (let index = 0; index < 40; index++) {
      sender.enqueue(span(String(index), { input: "x".repeat(30_000) }));
    }

    await sender.flush();
    expect(server.requests.length).toBeGreaterThan(1);
    expect(server.spans()).toHaveLength(40);
    for (const request of server.requests) {
      expect(Buffer.byteLength(JSON.stringify({ spans: request.spans }))).toBeLessThanOrEqual(1_000_000);
    }
  });

  it("drops the oldest spans when the queue is full", async () => {
    const server = fakeFetch();
    const sender = exporter(server.fetch, { maxBatchSpans: 2, maxQueueSpans: 2 });
    // Enqueue is synchronous, so the queue overflows before the first request ends.
    for (const name of ["1", "2", "3", "4", "5"]) {
      sender.enqueue(span(name));
    }

    await sender.flush();
    // The first full batch ("1", "2") left the queue at once; "3" was dropped for "5".
    expect(server.spans().map((item) => item.name)).toEqual(["1", "2", "4", "5"]);
    expect(sender.dropped).toBe(1);
  });

  it("stops waiting when the flush timeout expires", async () => {
    const hanging = (() => new Promise<Response>(() => undefined)) as typeof fetch;
    const sender = exporter(hanging, { requestTimeoutMs: 60_000 });
    sender.enqueue(span("x"));
    expect(await sender.flush(50)).toBe(false);
  });

  it("drops what is left at shutdown and accepts nothing after", async () => {
    const log = warnings();
    const server = fakeFetch({ status: 503, headers: { "Retry-After": "30" } });
    const sender = exporter(server.fetch);
    sender.enqueue(span("x"));
    await sender.shutdown(50);
    sender.enqueue(span("late"));
    expect(await sender.flush()).toBe(true);
    expect(server.spans().map((item) => item.name)).toEqual(["x"]);
    expect(sender.dropped).toBe(1);
    expect(log.some((line) => line.startsWith("pulse: dropped 1 spans"))).toBe(true);
  });
});
