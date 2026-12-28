/** What the integrations with other frameworks share. */

import { log } from "./log.js";
import type { Span } from "./span.js";

/** Model parameters recorded as OpenTelemetry GenAI attributes, by the names the frameworks use. */
export const PARAMETERS: Readonly<Record<string, string>> = {
  temperature: "gen_ai.request.temperature",
  topP: "gen_ai.request.top_p",
  top_p: "gen_ai.request.top_p",
  topK: "gen_ai.request.top_k",
  top_k: "gen_ai.request.top_k",
  maxOutputTokens: "gen_ai.request.max_tokens",
  max_output_tokens: "gen_ai.request.max_tokens",
  max_completion_tokens: "gen_ai.request.max_tokens",
  maxTokens: "gen_ai.request.max_tokens",
  max_tokens: "gen_ai.request.max_tokens",
  presencePenalty: "gen_ai.request.presence_penalty",
  frequencyPenalty: "gen_ai.request.frequency_penalty",
  seed: "gen_ai.request.seed",
};

export const USER_KEYS = ["userRef", "user_ref", "userId", "user_id"];
export const SESSION_KEYS = [
  "sessionRef",
  "session_ref",
  "sessionId",
  "session_id",
  "chatId",
  "conversationId",
  "conversation_id",
  "threadId",
  "thread_id",
];

// The frameworks' names for providers, where they differ from the price list's.
const PROVIDERS: Readonly<Record<string, string>> = {
  azure: "openai",
  azure_openai: "openai",
  google_genai: "google",
  google_vertexai: "google",
  vertex: "google",
  mistralai: "mistral",
  "x-ai": "xai",
};
// These sell other providers' models, named like "openai/gpt-5".
const RESELLERS = new Set(["gateway", "openrouter"]);

/**
 * Names a model call's provider and model as the price list does: `openai.responses`
 * and `openai.chat` are both OpenAI, and a gateway's `openai/gpt-5` is OpenAI's `gpt-5`.
 */
export function identify(span: Span, provider: unknown, model: unknown): void {
  const parts = typeof provider === "string" ? provider.toLowerCase().split(".") : [];
  const known = (owner: string): string => PROVIDERS[owner] ?? owner;
  let name = known(parts.includes("anthropic") ? "anthropic" : (parts[0] ?? ""));
  let id = typeof model === "string" ? model.replace(/^models\//, "") : "";
  const owner = known(id.slice(0, Math.max(id.indexOf("/"), 0)));
  if (RESELLERS.has(name)) {
    // The response can name the model alone; whose it is was in the request.
    name = owner || span.provider || name;
  }

  if (owner !== "" && owner === name) {
    id = id.slice(id.indexOf("/") + 1);
  }

  span.provider = name || span.provider;
  span.model = id || span.model;
}

/** The first of `keys` that `source` has a value for, as text. */
export function first(source: Readonly<Record<string, unknown>> | undefined, keys: readonly string[]): string | undefined {
  const value = keys.map((key) => source?.[key]).find((found) => (typeof found === "string" && found !== "") || typeof found === "number");
  return value === undefined ? undefined : String(value);
}

/**
 * What is running, by the framework's id for it. What never ends, such as a stream
 * nobody reads to its end, is forgotten past `limit`.
 */
export class Running<T> {
  private readonly entries = new Map<string, T>();

  constructor(private readonly limit = 10_000) {}

  get size(): number {
    return this.entries.size;
  }

  get(id: string | undefined): T | undefined {
    return id === undefined ? undefined : this.entries.get(id);
  }

  add(id: string, entry: T): void {
    this.entries.set(id, entry);
    if (this.entries.size > this.limit) {
      const [oldest] = this.entries.keys();
      this.entries.delete(oldest!);
    }
  }

  take(id: string): T | undefined {
    const entry = this.entries.get(id);
    this.entries.delete(id);
    return entry;
  }
}

/** A problem in Pulse is a line in the log, never an exception in the framework. */
export function safely(framework: string, record: () => void): void {
  try {
    record();
  } catch (error) {
    log.warn(`could not record a step of ${framework}`, error);
  }
}
