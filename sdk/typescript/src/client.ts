/** One configured connection to Pulse: the exporter, Privacy Shield, Budget Guard and the tracer. */

import { type Config, feedbackUrl, guardUrl, isSendableApiKey, spansUrl } from "./config.js";
import { BatchExporter } from "./exporter.js";
import { type FeedbackRating, makeFeedback } from "./feedback.js";
import { Guard } from "./guard.js";
import { log } from "./log.js";
import { type Masker, buildMasker } from "./privacy.js";
import { Tracer } from "./tracer.js";

export class Client {
  readonly exporter: BatchExporter | null;
  /** Budget Guard, when Pulse is configured to send and the guard is on. */
  readonly guard: Guard | null;
  readonly tracer: Tracer;
  private readonly masker: Masker | null;

  constructor(readonly config: Config) {
    // A key a server would refuse in a header is not sent at all; init() says why.
    const apiKey = config.enabled && config.apiKey !== undefined && isSendableApiKey(config.apiKey) ? config.apiKey : undefined;
    this.exporter =
      apiKey === undefined
        ? null
        : new BatchExporter({
            url: spansUrl(config),
            feedbackUrl: feedbackUrl(config),
            apiKey,
            flushIntervalMs: config.flushIntervalMs,
            maxBatchSpans: config.maxBatchSpans,
            maxQueueSpans: config.maxQueueSpans,
            maxRetries: config.maxRetries,
            requestTimeoutMs: config.requestTimeoutMs,
            shutdownTimeoutMs: config.shutdownTimeoutMs,
            fetch: config.fetch,
          });
    this.masker = this.exporter === null ? null : buildMasker(config.privacy, { key: config.privacyKey, apiKey: config.apiKey });
    this.guard =
      apiKey === undefined || !config.guard
        ? null
        : new Guard({
            url: guardUrl(config),
            apiKey,
            onError: config.guardOnError,
            timeoutMs: Math.min(config.requestTimeoutMs, 5_000),
            fetch: config.fetch,
          });
    this.tracer = new Tracer(this.exporter, {
      sampleRate: config.sampleRate,
      captureContent: config.captureContent,
      privacy: this.masker,
      guard: this.guard,
    });
    this.guard?.start();
  }

  /** Queues what a person thought of a trace's answer; see `feedback` in the package. */
  feedback(traceId: string | undefined, rating: FeedbackRating, options: { comment?: string } = {}): void {
    if (this.exporter === null) {
      return;
    }

    try {
      const feedback = makeFeedback(traceId, rating, options?.comment, {
        masking: this.masker,
        captureContent: this.config.captureContent,
      });
      if (feedback !== undefined) {
        this.exporter.enqueueFeedback(feedback);
      }
    } catch (error) {
      log.warn("could not send feedback", error);
    }
  }

  /** Sends queued spans and feedback now; resolves to false if the timeout expired first. */
  flush(timeoutMs?: number): Promise<boolean> {
    return this.exporter === null ? Promise.resolve(true) : this.exporter.flush(timeoutMs);
  }

  /** Flushes and stops sending, and stops the guard's refresh. */
  shutdown(timeoutMs?: number): Promise<void> {
    this.guard?.stop();
    return this.exporter === null ? Promise.resolve() : this.exporter.shutdown(timeoutMs);
  }
}
