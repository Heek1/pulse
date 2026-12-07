/** Background batching sender. It never blocks the application and never throws into it. */

import { promisify } from "node:util";
import { gzip as gzipCallback } from "node:zlib";
import { log } from "./log.js";
import type { WireSpan } from "./span.js";
import type { SpanSink } from "./tracer.js";
import { VERSION } from "./version.js";
import { MAX_BODY_BYTES, byteLength } from "./wire.js";

const gzip = promisify(gzipCallback);

const RETRYABLE = new Set([408, 425, 429, 500, 502, 503, 504]);
const MAX_DELAY_MS = 60_000;

export interface ExporterOptions {
  url: string;
  apiKey: string;
  flushIntervalMs: number;
  maxBatchSpans: number;
  maxQueueSpans: number;
  maxRetries: number;
  requestTimeoutMs: number;
  shutdownTimeoutMs: number;
  fetch?: typeof fetch | undefined;
  /** A number in [0, 1) for backoff jitter; `Math.random` by default. */
  random?: () => number;
}

/**
 * Queues finished spans and sends them every `flushIntervalMs` or `maxBatchSpans`
 * spans, whichever comes first.
 *
 * - Bodies are gzip-compressed JSON in the ingest contract's shape.
 * - 429, 503, other 5xx and network errors are retried with jittered exponential
 *   backoff, honouring `Retry-After`; client errors (a bad key, an invalid batch)
 *   are logged and dropped, because retrying cannot fix them.
 * - When the queue is full the oldest spans are dropped and counted: memory stays
 *   bounded even when Pulse is unreachable for a long time.
 * - Its timers never keep the process alive on their own.
 */
export class BatchExporter implements SpanSink {
  /** Spans dropped: queue overflow, rejected batches, retries exhausted. */
  dropped = 0;
  /** Spans Pulse accepted. */
  sent = 0;

  private readonly queue: WireSpan[] = [];
  private readonly random: () => number;
  private timer: ReturnType<typeof setInterval> | null = null;
  private draining: Promise<void> | null = null;
  private stopping = false;
  private wake: (() => void) | null = null;

  constructor(private readonly options: ExporterOptions) {
    this.random = options.random ?? Math.random;
  }

  /** Adds a finished span; returns immediately. */
  enqueue(span: WireSpan): void {
    if (this.stopping) {
      return;
    }

    if (this.queue.length >= this.options.maxQueueSpans) {
      this.queue.shift();
      this.dropped += 1;
    }

    this.queue.push(span);
    if (this.timer === null) {
      this.timer = setInterval(() => void this.drain(), this.options.flushIntervalMs);
      this.timer.unref();
    }

    if (this.queue.length >= this.options.maxBatchSpans) {
      void this.drain();
    }
  }

  /** Sends everything queued so far. Resolves to false if `timeoutMs` expired first. */
  async flush(timeoutMs: number = this.options.shutdownTimeoutMs): Promise<boolean> {
    if (this.queue.length === 0 && this.draining === null) {
      return true; // schedules nothing, so an exit hook that flushes lets the process end
    }

    const done = (async () => {
      do {
        await this.drain();
      } while (this.queue.length > 0 && !this.stopping);
      return true;
    })();
    let timer: ReturnType<typeof setTimeout> | undefined;
    // This timer is not unref'd: an awaited flush keeps the process alive until it ends.
    const expired = new Promise<boolean>((resolve) => {
      timer = setTimeout(() => resolve(false), timeoutMs);
    });
    try {
      return await Promise.race([done, expired]);
    } finally {
      clearTimeout(timer);
    }
  }

  /** Flushes, then stops sending. Spans still queued after `timeoutMs` are dropped. Safe to call more than once. */
  async shutdown(timeoutMs: number = this.options.shutdownTimeoutMs): Promise<void> {
    if (this.stopping) {
      return;
    }

    await this.flush(timeoutMs);
    this.stopping = true;
    if (this.timer !== null) {
      clearInterval(this.timer);
      this.timer = null;
    }

    this.wake?.();
    if (this.queue.length > 0) {
      this.dropped += this.queue.length;
      log.warn(`dropped ${this.queue.length} spans that could not be sent before shutdown`);
      this.queue.length = 0;
    }
  }

  /** Sends queued batches one after another; concurrent calls share one run. */
  private drain(): Promise<void> {
    this.draining ??= (async () => {
      try {
        while (this.queue.length > 0 && !this.stopping) {
          const batch = this.queue.splice(0, this.options.maxBatchSpans);
          await this.sendSafely(batch);
        }
      } finally {
        this.draining = null;
      }
    })();
    return this.draining;
  }

  private async sendSafely(batch: WireSpan[]): Promise<void> {
    try {
      await this.send(batch);
    } catch (error) {
      this.dropped += batch.length;
      log.warn(`dropped ${batch.length} spans after an unexpected error`, error);
    }
  }

  private async send(batch: WireSpan[]): Promise<void> {
    const raw = JSON.stringify({ spans: batch });
    if (byteLength(raw) > MAX_BODY_BYTES && batch.length > 1) {
      // The API refuses bodies over 1 MiB without retry; halves are sent separately.
      const middle = Math.floor(batch.length / 2);
      await this.send(batch.slice(0, middle));
      await this.send(batch.slice(middle));
      return;
    }

    const body = await gzip(raw);
    const headers = {
      "Content-Type": "application/json",
      "Content-Encoding": "gzip",
      "User-Agent": `pulse-llm-typescript/${VERSION}`,
      Authorization: `Bearer ${this.options.apiKey}`,
    };
    const send = this.options.fetch ?? fetch;
    const attempts = this.options.maxRetries + 1;
    for (let attempt = 0; attempt < attempts; attempt++) {
      let delay: number | null = null;
      try {
        const response = await send(this.options.url, {
          method: "POST",
          headers,
          body,
          signal: AbortSignal.timeout(this.options.requestTimeoutMs),
        });
        await response.body?.cancel().catch(() => undefined); // frees the connection
        if (response.ok) {
          this.sent += batch.length;
          return;
        }

        if (!RETRYABLE.has(response.status)) {
          this.dropped += batch.length;
          const hint = response.status === 401 || response.status === 403 ? " (check the API key)" : "";
          log.warn(`Pulse rejected ${batch.length} spans with HTTP ${response.status}${hint}; not retrying`);
          return;
        }

        delay = retryAfter(response.headers.get("retry-after"));
      } catch (error) {
        log.debug(`send failed (${String(error)}), attempt ${attempt + 1}`);
      }

      if (attempt === attempts - 1 || this.stopping) {
        break;
      }

      await this.sleep(Math.min(delay ?? this.backoff(attempt), MAX_DELAY_MS));
      if (this.stopping) {
        break;
      }
    }

    this.dropped += batch.length;
    log.warn(`dropped ${batch.length} spans after ${attempts} attempts`);
  }

  private backoff(attempt: number): number {
    return Math.min(30_000, 500 * 2 ** attempt) * (0.5 + this.random() / 2);
  }

  /** Waits without keeping the process alive; `shutdown()` cuts it short. */
  private sleep(ms: number): Promise<void> {
    return new Promise((resolve) => {
      const done = () => {
        clearTimeout(timer);
        this.wake = null;
        resolve();
      };
      const timer = setTimeout(done, ms);
      timer.unref();
      this.wake = done;
    });
  }
}

/** `Retry-After` in seconds, as milliseconds; `null` when absent or not a number. */
function retryAfter(value: string | null): number | null {
  if (value === null || value.trim() === "") {
    return null;
  }

  const seconds = Number(value);
  return Number.isFinite(seconds) ? Math.max(0, seconds) * 1000 : null;
}
