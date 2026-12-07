/** One configured connection to Pulse: the exporter, Privacy Shield and the tracer. */

import { type Config, isSendableApiKey, spansUrl } from "./config.js";
import { BatchExporter } from "./exporter.js";
import { buildMasker } from "./privacy.js";
import { Tracer } from "./tracer.js";

export class Client {
  readonly exporter: BatchExporter | null;
  readonly tracer: Tracer;

  constructor(readonly config: Config) {
    // A key a server would refuse in a header is not sent at all; init() says why.
    const apiKey = config.enabled && config.apiKey !== undefined && isSendableApiKey(config.apiKey) ? config.apiKey : undefined;
    this.exporter =
      apiKey === undefined
        ? null
        : new BatchExporter({
            url: spansUrl(config),
            apiKey,
            flushIntervalMs: config.flushIntervalMs,
            maxBatchSpans: config.maxBatchSpans,
            maxQueueSpans: config.maxQueueSpans,
            maxRetries: config.maxRetries,
            requestTimeoutMs: config.requestTimeoutMs,
            shutdownTimeoutMs: config.shutdownTimeoutMs,
            fetch: config.fetch,
          });
    const masker = this.exporter === null ? null : buildMasker(config.privacy, { key: config.privacyKey, apiKey: config.apiKey });
    this.tracer = new Tracer(this.exporter, {
      sampleRate: config.sampleRate,
      captureContent: config.captureContent,
      privacy: masker,
    });
  }

  /** Sends queued spans now; resolves to false if the timeout expired first. */
  flush(timeoutMs?: number): Promise<boolean> {
    return this.exporter === null ? Promise.resolve(true) : this.exporter.flush(timeoutMs);
  }

  /** Flushes and stops sending. */
  shutdown(timeoutMs?: number): Promise<void> {
    return this.exporter === null ? Promise.resolve() : this.exporter.shutdown(timeoutMs);
  }
}
