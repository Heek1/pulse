/**
 * Replay in the static demo. The demo calls no model: a replay is simulated
 * from the recorded answer, shortened the way a much cheaper model tends to
 * answer, and priced and timed from the target model's price and speed. The
 * dashboard says so next to every simulated result.
 */
import type { ProviderKeys, ReplayPrompt, ReplaySide, ReplayTurn } from "../api/types";
import { costAt, findPrice } from "./prices";
import { hash, random, SPEED } from "./simulator";

/** The demo project has a key for each provider, so every part of Replay can be seen. */
export const DEMO_PROVIDER_KEYS: ProviderKeys = {
  providers: ["openai", "anthropic"],
  keys: [
    { provider: "openai", hint: "d3mo", updatedAt: "2026-11-20T10:12:00.000Z" },
    { provider: "anthropic", hint: "x9Lq", updatedAt: "2026-11-20T10:14:00.000Z" },
  ],
};

export const DEMO_NO_ANSWER = "The demo replays calls that recorded a text answer, and this one did not.";

const NO_PROMPT = "This span has no recorded prompt: content capture was off, or it is not a model call.";
const UNRECOGNIZED =
  "This span's prompt is not in a shape Replay knows: OpenAI or Anthropic messages, Gemini contents, or OpenTelemetry GenAI messages.";
const NO_USER_TURN = "The conversation must end with a user turn for a model to answer it.";

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** The prompt of a simulated model call, which records OpenAI chat messages with text content. */
export function demoPrompt(input: unknown): { prompt: ReplayPrompt | null; problem: string | null } {
  if (input === null || input === undefined) {
    return { prompt: null, problem: NO_PROMPT };
  }

  if (!isRecord(input) || !Array.isArray(input.messages)) {
    return { prompt: null, problem: UNRECOGNIZED };
  }

  const system: string[] = [];
  const messages: ReplayTurn[] = [];
  for (const message of input.messages) {
    if (!isRecord(message) || typeof message.content !== "string") {
      return { prompt: null, problem: UNRECOGNIZED };
    }

    if (message.role === "system") {
      system.push(message.content);
    } else if (message.role === "user" || message.role === "assistant") {
      messages.push({ role: message.role, text: message.content });
    } else {
      return { prompt: null, problem: UNRECOGNIZED };
    }
  }

  if (messages.length === 0 || messages[messages.length - 1]!.role !== "user") {
    return { prompt: null, problem: messages.length === 0 && system.length === 0 ? NO_PROMPT : NO_USER_TURN };
  }

  return { prompt: { system: system.length > 0 ? system.join("\n\n") : null, messages }, problem: null };
}

/** The text of a simulated call's answer: `{content}` or an assistant message; null for tool calls or nothing. */
export function demoOutputText(output: unknown): string | null {
  if (typeof output === "string") {
    return output;
  }

  return isRecord(output) && typeof output.content === "string" ? output.content : null;
}

/** Sentences and list lines, each with the space or line break after it. */
function sentences(text: string): string[] {
  return text.match(/[^.!?\n]+(?:[.!?]+|\n+|$)\s*/g) ?? [text];
}

/** The text cut to about `share` of its length, at a word boundary. */
function cut(text: string, share: number): string {
  const at = Math.max(1, Math.floor(text.length * share));
  const space = text.lastIndexOf(" ", at);
  return text.slice(0, space > 0 ? space : at).trimEnd();
}

function promptLength(prompt: ReplayPrompt): number {
  return (prompt.system?.length ?? 0) + prompt.messages.reduce((sum, turn) => sum + turn.text.length, 0);
}

export interface SimulatedReplay {
  /** The recorded call and its answer's text. */
  recorded: ReplaySide;
  prompt: ReplayPrompt;
  edited: boolean;
  provider: string;
  model: string;
  maxTokens: number;
  /** The span, so the same replay gives the same answer. */
  spanId: string;
}

/**
 * What the target model would plausibly answer. The words come from the
 * recorded answer (shortened when the target is much cheaper per output token);
 * tokens, latency, cost and the stop reason follow from the target model.
 */
export function simulateReplay(run: SimulatedReplay): ReplaySide {
  const { recorded, provider, model, maxTokens } = run;
  const recordedText = recorded.output ?? "";
  const r = random(hash(Number.parseInt(run.spanId.slice(0, 8), 16) || 0, [...model].reduce((h, c) => Math.imul(h, 31) + c.charCodeAt(0), 7)));
  const price = findPrice(provider, model);
  const recordedPrice = recorded.provider && recorded.model ? findPrice(recorded.provider, recorded.model) : undefined;
  const cheaper = price !== undefined && recordedPrice !== undefined && price.outputPerMTok < recordedPrice.outputPerMTok * 0.5;

  const parts = sentences(recordedText);
  let text = cheaper && parts.length > 1 ? parts.slice(0, Math.max(1, Math.round(parts.length * 0.6))).join("").trimEnd() : recordedText;

  const inputTokens = run.edited || recorded.inputTokens === null ? Math.max(1, Math.round(promptLength(run.prompt) / 4)) : recorded.inputTokens;
  const jitter = 0.92 + r() * 0.16;
  let outputTokens =
    recorded.outputTokens !== null && recordedText.length > 0
      ? Math.max(1, Math.round((recorded.outputTokens * text.length * jitter) / recordedText.length))
      : Math.max(1, Math.round((text.length / 4) * jitter));

  let stopped = false;
  if (outputTokens > maxTokens) {
    text = cut(text, maxTokens / outputTokens);
    outputTokens = maxTokens;
    stopped = true;
  }

  const speed = SPEED[model] ?? { firstTokenMs: 500, msPerToken: 9 };
  const durationMs = Math.round((speed.firstTokenMs + outputTokens * speed.msPerToken) * (0.85 + r() * 0.35));
  const finished = provider === "anthropic" ? "end_turn" : "stop";
  const limited = provider === "anthropic" ? "max_tokens" : "length";
  return {
    provider,
    model,
    output: text,
    inputTokens,
    outputTokens,
    costUsd: price === undefined ? null : costAt(price, inputTokens, outputTokens),
    durationMs,
    finishReason: stopped ? limited : finished,
  };
}
