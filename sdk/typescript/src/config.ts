/** Configuration, from options or `PULSE_*` environment variables. */

import type { Logger } from "./log.js";
import { checkShield, type PrivacyShieldOptions } from "./privacy.js";
import { trimCharacter } from "./wire.js";

export const DEFAULT_ENDPOINT = "http://localhost:8080";

export interface PulseOptions {
  /** A project API key (`pk_…`); defaults to `PULSE_API_KEY`. Without one nothing is sent. */
  apiKey?: string;
  /** Where Pulse runs; defaults to `PULSE_ENDPOINT` or http://localhost:8080. */
  endpoint?: string;
  /** False turns the SDK into a no-op (`PULSE_ENABLED`). */
  enabled?: boolean;
  /** The share of traces to send, from 0 to 1 (`PULSE_SAMPLE_RATE`). */
  sampleRate?: number;
  /** False sends no prompts or outputs, only timings, tokens and costs (`PULSE_CAPTURE_CONTENT`). */
  captureContent?: boolean;
  /** Privacy Shield: on by default; options tune it, false turns it off (`PULSE_PRIVACY`). */
  privacy?: boolean | PrivacyShieldOptions;
  /** The key for Privacy Shield's placeholders (`PULSE_PRIVACY_KEY`). */
  privacyKey?: string;
  flushIntervalMs?: number;
  maxBatchSpans?: number;
  maxQueueSpans?: number;
  maxRetries?: number;
  requestTimeoutMs?: number;
  /** How long `shutdown()` and the exit hook wait for queued spans. */
  shutdownTimeoutMs?: number;
  /** Budget Guard: fetch the project's budget state and apply its policy to wrapped calls (`PULSE_GUARD`). */
  guard?: boolean;
  /** "open" (default): calls run as asked while Pulse cannot be reached; "closed" applies the policy instead (`PULSE_GUARD_ON_ERROR`). */
  guardOnError?: "open" | "closed";
  /** Sends requests; the global `fetch` by default. */
  fetch?: typeof fetch;
  /** Receives the SDK's warnings; the console by default. */
  logger?: Logger;
}

export interface Config {
  apiKey: string | undefined;
  endpoint: string;
  enabled: boolean;
  sampleRate: number;
  captureContent: boolean;
  privacy: boolean | PrivacyShieldOptions;
  privacyKey: string | undefined;
  flushIntervalMs: number;
  maxBatchSpans: number;
  maxQueueSpans: number;
  maxRetries: number;
  requestTimeoutMs: number;
  shutdownTimeoutMs: number;
  guard: boolean;
  guardOnError: "open" | "closed";
  fetch: typeof fetch | undefined;
}

// What a terminal wraps pasted text in when bracketed paste is on: invisible on
// screen, but no HTTP server accepts a header that contains them.
const PASTE_MARKERS = ["\u001b[200~", "\u001b[201~"];
const BYTE_ORDER_MARK = "﻿";

/**
 * Removes what copying and pasting leaves around a key: whitespace and line
 * breaks, a byte order mark, and a terminal's bracketed-paste markers.
 */
export function cleanApiKey(value: string | undefined): string | undefined {
  if (value === undefined) {
    return undefined;
  }

  let cleaned = value;
  for (const marker of PASTE_MARKERS) {
    cleaned = cleaned.replaceAll(marker, "");
  }

  cleaned = trimCharacter(cleaned.trim(), BYTE_ORDER_MARK).trim();
  return cleaned === "" ? undefined : cleaned;
}

/** True if the key fits in an HTTP header: printable ASCII, without spaces. */
export function isSendableApiKey(value: string): boolean {
  return /^[\x21-\x7e]+$/.test(value);
}

type Environment = Readonly<Record<string, string | undefined>>;

function envBool(env: Environment, name: string): boolean | undefined {
  const value = env[name];
  return value === undefined ? undefined : ["1", "true", "yes", "on"].includes(value.trim().toLowerCase());
}

function envNumber(env: Environment, name: string): number | undefined {
  const value = env[name]?.trim();
  return value ? Number(value) : undefined;
}

/** Builds a config: options win over `PULSE_*` variables, which win over defaults. Throws on values that cannot work. */
export function resolveConfig(options: PulseOptions = {}, env: Environment = process.env): Config {
  const config: Config = {
    apiKey: cleanApiKey(options.apiKey ?? env.PULSE_API_KEY),
    endpoint: options.endpoint ?? env.PULSE_ENDPOINT ?? DEFAULT_ENDPOINT,
    enabled: options.enabled ?? envBool(env, "PULSE_ENABLED") ?? true,
    sampleRate: options.sampleRate ?? envNumber(env, "PULSE_SAMPLE_RATE") ?? 1,
    captureContent: options.captureContent ?? envBool(env, "PULSE_CAPTURE_CONTENT") ?? true,
    privacy: options.privacy ?? envBool(env, "PULSE_PRIVACY") ?? true,
    privacyKey: options.privacyKey ?? (env.PULSE_PRIVACY_KEY || undefined),
    flushIntervalMs: options.flushIntervalMs ?? 2_000,
    maxBatchSpans: options.maxBatchSpans ?? 100,
    maxQueueSpans: options.maxQueueSpans ?? 10_000,
    maxRetries: options.maxRetries ?? 5,
    requestTimeoutMs: options.requestTimeoutMs ?? 10_000,
    shutdownTimeoutMs: options.shutdownTimeoutMs ?? 5_000,
    guard: options.guard ?? envBool(env, "PULSE_GUARD") ?? true,
    guardOnError: (options.guardOnError ?? (env.PULSE_GUARD_ON_ERROR?.trim().toLowerCase() || "open")) as Config["guardOnError"],
    fetch: options.fetch,
  };

  if (!/^https?:\/\//.test(config.endpoint)) {
    throw new RangeError("endpoint must be an http:// or https:// URL");
  }

  if (!(config.sampleRate >= 0 && config.sampleRate <= 1)) {
    throw new RangeError("sampleRate must be between 0 and 1");
  }

  if (!(config.flushIntervalMs > 0 && config.requestTimeoutMs > 0 && config.shutdownTimeoutMs >= 0)) {
    throw new RangeError("intervals and timeouts must be positive");
  }

  if (!(Number.isInteger(config.maxBatchSpans) && config.maxBatchSpans >= 1 && config.maxBatchSpans <= 500)) {
    throw new RangeError("maxBatchSpans must be a whole number from 1 to 500 (the ingest limit)");
  }

  if (!(config.maxQueueSpans >= config.maxBatchSpans)) {
    throw new RangeError("maxQueueSpans must be at least maxBatchSpans");
  }

  if (!(Number.isInteger(config.maxRetries) && config.maxRetries >= 0)) {
    throw new RangeError("maxRetries must be a whole number, 0 or more");
  }

  if (config.guardOnError !== "open" && config.guardOnError !== "closed") {
    throw new RangeError(`guardOnError must be "open" or "closed"`);
  }

  if (typeof config.privacy === "object") {
    checkShield(config.privacy);
  }

  return config;
}

/** Full URL of the ingest endpoint. */
export const spansUrl = (config: Config): string => `${trimCharacter(config.endpoint, "/", "end")}/v1/spans`;
/** Full URL of the user feedback endpoint. */
export const feedbackUrl = (config: Config): string => `${trimCharacter(config.endpoint, "/", "end")}/v1/feedback`;
/** Full URL of the Budget Guard state. */
export const guardUrl = (config: Config): string => `${trimCharacter(config.endpoint, "/", "end")}/v1/guard`;
