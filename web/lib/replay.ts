/**
 * Replay in the dashboard (docs/decisions/0035): the checks the API makes on a
 * provider key and an edited prompt, so the form can say what is wrong before
 * sending, and what the two sides of a replay show next to each other.
 */
import type { ModelPrice, ReplayPrompt, ReplayRole, ReplaySide, ReplayTurn } from "./api/types";
import { formatDuration } from "./format";
import { formatShare } from "./modelSwap";

/** The providers Replay calls, in the order the API lists them. */
export const REPLAY_PROVIDERS = ["openai", "anthropic"] as const;

export const MAX_REPLAY_TOKENS = 8_192;
export const MAX_REPLAY_TURNS = 200;
export const MAX_REPLAY_LENGTH = 200_000;
const MAX_MODEL_LENGTH = 128;
const KEY_LENGTH = { min: 20, max: 512 } as const;

const LABELS: Readonly<Record<string, string>> = { openai: "OpenAI", anthropic: "Anthropic", google: "Google" };

/** "OpenAI", "Anthropic"; other providers by their own name. */
export function providerLabel(provider: string): string {
  return LABELS[provider] ?? provider;
}

/** What is wrong with a pasted key, as the API would say it; null when its shape is fine. */
export function keyProblem(key: string): string | null {
  if (key === "") {
    return "A key is required.";
  }

  if (key.length < KEY_LENGTH.min || key.length > KEY_LENGTH.max) {
    return `A provider key is ${KEY_LENGTH.min} to ${KEY_LENGTH.max} characters.`;
  }

  for (let i = 0; i < key.length; i++) {
    const code = key.charCodeAt(i);
    if (code < 0x21 || code > 0x7e) {
      return "Paste the key alone: printable characters, no spaces or line breaks.";
    }
  }

  return null;
}

export function modelProblem(model: string): string | null {
  if (model.length === 0 || model.length > MAX_MODEL_LENGTH || !/^[\x21-\x7e]+$/.test(model)) {
    return `A model id of 1 to ${MAX_MODEL_LENGTH} visible ASCII characters, such as gpt-4.1-mini.`;
  }

  return null;
}

/** The token limit typed into the form, or why it cannot be used. */
export function readMaxTokens(text: string): { value: number; problem: null } | { value: null; problem: string } {
  const value = /^\d{1,5}$/.test(text.trim()) ? Number(text.trim()) : Number.NaN;
  return value >= 1 && value <= MAX_REPLAY_TOKENS
    ? { value, problem: null }
    : { value: null, problem: `From 1 to ${MAX_REPLAY_TOKENS.toLocaleString("en-US")} tokens.` };
}

/** A prompt as the form edits it: the system text is a plain string. */
export interface EditablePrompt {
  system: string;
  messages: ReplayTurn[];
}

/** An editable copy of the recorded prompt, or one empty user turn when there is none to start from. */
export function editablePrompt(prompt: ReplayPrompt | null): EditablePrompt {
  return prompt === null
    ? { system: "", messages: [{ role: "user", text: "" }] }
    : { system: prompt.system ?? "", messages: prompt.messages.map((turn) => ({ ...turn })) };
}

const TOO_LONG = `Replay sends at most ${MAX_REPLAY_TURNS} turns and ${MAX_REPLAY_LENGTH.toLocaleString("en-US")} characters.`;

/** What the API would refuse in an edited prompt, in its words; null when it can be sent. */
export function promptProblem(prompt: EditablePrompt): string | null {
  const { messages } = prompt;
  if (messages.length > MAX_REPLAY_TURNS) {
    return TOO_LONG;
  }

  if (messages.some((turn) => turn.text.trim() === "")) {
    return "Each turn needs some text.";
  }

  if (messages.length === 0 || messages[messages.length - 1]!.role !== "user") {
    return "The conversation must end with a user turn for a model to answer it.";
  }

  const length = prompt.system.trim().length + messages.reduce((sum, turn) => sum + turn.text.length, 0);
  return length > MAX_REPLAY_LENGTH ? TOO_LONG : null;
}

/** The turn to add after the last one: the other speaker. */
export function nextRole(messages: readonly ReplayTurn[]): ReplayRole {
  return messages.length > 0 && messages[messages.length - 1]!.role === "user" ? "assistant" : "user";
}

/** True when the edited prompt is the one that was recorded, so the API can read it from the span itself. */
export function samePrompt(edited: EditablePrompt, recorded: ReplayPrompt | null): boolean {
  if (recorded === null) {
    return false;
  }

  return (
    edited.system.trim() === (recorded.system ?? "").trim() &&
    edited.messages.length === recorded.messages.length &&
    edited.messages.every((turn, i) => turn.role === recorded.messages[i]!.role && turn.text === recorded.messages[i]!.text)
  );
}

/** A run of text on one side of a diff: shared with the other side, or only on this one. */
export interface DiffPart {
  text: string;
  changed: boolean;
}

/** Above this many word pairs the diff is not worth the time; the outputs are shown as they are. */
const MAX_DIFF_CELLS = 2_000_000;

function tokens(text: string): string[] {
  return text.match(/\S+|\s+/g) ?? [];
}

function isSpace(token: string): boolean {
  return /^\s/.test(token);
}

/** Joins tokens into parts; space between two changed words is changed too, so a change reads as one run. */
function toParts(list: readonly string[], kept: readonly boolean[]): DiffPart[] {
  const flags: boolean[] = [];
  let word = 0;
  for (const token of list) {
    flags.push(isSpace(token) ? false : !kept[word++]!);
  }

  const parts: DiffPart[] = [];
  for (let i = 0; i < list.length; i++) {
    const changed = isSpace(list[i]!) ? i > 0 && i < list.length - 1 && flags[i - 1]! && flags[i + 1]! : flags[i]!;
    const last = parts[parts.length - 1];
    if (last !== undefined && last.changed === changed) {
      last.text += list[i]!;
    } else {
      parts.push({ text: list[i]!, changed });
    }
  }

  return parts;
}

/**
 * A word-level diff of two outputs: each side's text, marked where the other
 * side does not have its words (longest common subsequence). Null when the
 * outputs are too long to compare quickly.
 */
export function diffWords(before: string, after: string): { before: DiffPart[]; after: DiffPart[] } | null {
  const left = tokens(before);
  const right = tokens(after);
  const a = left.filter((token) => !isSpace(token));
  const b = right.filter((token) => !isSpace(token));

  // Shared ends need no table.
  let start = 0;
  while (start < a.length && start < b.length && a[start] === b[start]) {
    start++;
  }

  let end = 0;
  while (end < a.length - start && end < b.length - start && a[a.length - 1 - end] === b[b.length - 1 - end]) {
    end++;
  }

  const n = a.length - start - end;
  const m = b.length - start - end;
  if (n * m > MAX_DIFF_CELLS) {
    return null;
  }

  const keptA = new Array<boolean>(a.length).fill(true);
  const keptB = new Array<boolean>(b.length).fill(true);
  keptA.fill(false, start, start + n);
  keptB.fill(false, start, start + m);
  if (n > 0 && m > 0) {
    // table[i * width + j]: the longest common subsequence of the middle words of a from i and of b from j.
    const width = m + 1;
    const table = new Uint32Array((n + 1) * width);
    for (let i = n - 1; i >= 0; i--) {
      for (let j = m - 1; j >= 0; j--) {
        table[i * width + j] =
          a[start + i] === b[start + j]
            ? table[(i + 1) * width + j + 1]! + 1
            : Math.max(table[(i + 1) * width + j]!, table[i * width + j + 1]!);
      }
    }

    let i = 0;
    let j = 0;
    while (i < n && j < m) {
      if (a[start + i] === b[start + j]) {
        keptA[start + i] = true;
        keptB[start + j] = true;
        i++;
        j++;
      } else if (table[(i + 1) * width + j]! >= table[i * width + j + 1]!) {
        i++;
      } else {
        j++;
      }
    }
  }

  return { before: toParts(left, keptA), after: toParts(right, keptB) };
}

/** A change from the recorded call to the replay: the difference, and that as a share of the recorded value. */
export interface Change {
  diff: number;
  share: number | null;
}

function change(recorded: number | null, replayed: number | null): Change | null {
  if (recorded === null || replayed === null) {
    return null;
  }

  return { diff: replayed - recorded, share: recorded > 0 ? (replayed - recorded) / recorded : null };
}

export interface Comparison {
  costUsd: Change | null;
  durationMs: Change | null;
  inputTokens: Change | null;
  outputTokens: Change | null;
}

export function compareSides(original: ReplaySide, replay: ReplaySide): Comparison {
  return {
    costUsd: change(original.costUsd, replay.costUsd),
    durationMs: change(original.durationMs, replay.durationMs),
    inputTokens: change(original.inputTokens, replay.inputTokens),
    outputTokens: change(original.outputTokens, replay.outputTokens),
  };
}

/** Under 50 ms a difference in latency is noise. */
const SAME_TIME_MS = 50;

/** "costs 91% less", "costs 12% more", "costs the same". */
function costWords(cost: Change): string {
  if (cost.share === null) {
    return cost.diff === 0 ? "costs the same" : "costs more";
  }

  const share = formatShare(cost.share).replace(/^[−+]/, "");
  return share === "0%" ? "costs the same" : `costs ${share} ${cost.diff < 0 ? "less" : "more"}`;
}

/** "answered 400 ms faster", "answered 1.2 s slower", "answered as fast". */
function timeWords(time: Change): string {
  return Math.abs(time.diff) < SAME_TIME_MS
    ? "answered as fast"
    : `answered ${formatDuration(Math.abs(time.diff))} ${time.diff < 0 ? "faster" : "slower"}`;
}

/** The comparison in a sentence: "The replay costs 91% less and answered 400 ms faster." */
export function replayHeadline(comparison: Comparison): string {
  const parts: string[] = [];
  if (comparison.costUsd !== null) {
    parts.push(costWords(comparison.costUsd));
  }

  if (comparison.durationMs !== null) {
    parts.push(timeWords(comparison.durationMs));
  }

  return parts.length === 0 ? "The replay answered." : `The replay ${parts.join(" and ")}.`;
}

/** A change as a table shows it: "−91%" or "+1.2 s"; null when there is nothing to add. */
export function formatChange(value: Change | null, unit: "share" | "ms"): string | null {
  if (value === null) {
    return null;
  }

  if (unit === "ms") {
    return Math.abs(value.diff) < SAME_TIME_MS ? null : `${value.diff < 0 ? "−" : "+"}${formatDuration(Math.abs(value.diff))}`;
  }

  if (value.share === null) {
    return null;
  }

  const text = formatShare(value.share);
  return text === "0%" ? null : text;
}

const FINISH_REASONS: Readonly<Record<string, string>> = {
  stop: "Finished",
  end_turn: "Finished",
  stop_sequence: "Finished",
  length: "Hit the token limit",
  max_tokens: "Hit the token limit",
  content_filter: "Filtered",
  refusal: "Refused",
  tool_calls: "Asked for a tool",
  tool_use: "Asked for a tool",
};

/** Why the model stopped, in words; the provider's own term when it is not one of the usual ones. */
export function finishReasonText(reason: string | null): string | null {
  if (reason === null || reason.trim() === "") {
    return null;
  }

  // OpenTelemetry records the reasons as a list; the first is the answer's.
  const first = reason.replace(/^\[|\]$/g, "").split(",")[0]!.trim().replace(/^"|"$/g, "");
  return FINISH_REASONS[first] ?? first;
}

/** The model a replay on another provider starts from. */
const STARTING_MODELS: Readonly<Record<string, string>> = { openai: "gpt-5-mini", anthropic: "claude-haiku-5-5" };

/** A small, cheap model of the provider, to start a form with; empty for a provider without one. */
export function startingModel(provider: string): string {
  return STARTING_MODELS[provider] ?? "";
}

/**
 * The model the form suggests: a cheaper sibling of the recorded model when the
 * price list has one (gpt-4.1 → gpt-4.1-mini, gpt-5-mini → gpt-5-nano, a
 * Sonnet or Opus → Haiku), the recorded model itself otherwise, and a small
 * current model when the provider is another one.
 */
export function suggestModel(prices: readonly ModelPrice[], provider: string, recorded: { provider: string | null; model: string | null }): string {
  const known = (model: string) => prices.some((price) => price.provider === provider && price.model === model);
  const fallback = STARTING_MODELS[provider] ?? prices.find((price) => price.provider === provider)?.model ?? "";
  if (recorded.provider !== provider || recorded.model === null) {
    return fallback;
  }

  const model = recorded.model;
  const candidates = [`${model}-mini`, model.replace(/-mini$/, "-nano")];
  if (provider === "anthropic" && !/haiku/.test(model)) {
    candidates.push(STARTING_MODELS.anthropic!);
  }

  return candidates.find((candidate) => candidate !== model && known(candidate)) ?? model;
}
