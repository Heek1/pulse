/**
 * Prompt blocks: model calls made inside one say which prompt, and which version
 * of it, they ran with (docs/decisions/0048). The block lives in the async context,
 * like the current span, so it follows `await`.
 */

import { AsyncLocalStorage } from "node:async_hooks";
import { log } from "./log.js";
import { shared } from "./shared.js";

export const NAME_ATTRIBUTE = "gen_ai.prompt.name";
export const VERSION_ATTRIBUTE = "gen_ai.prompt.version";
export const MAX_NAME_LENGTH = 128;
export const MAX_VERSION_LENGTH = 64;

/** A prompt's name and, when given, its version. */
export interface PromptRef {
  readonly name: string;
  readonly version?: string;
}

const storage = shared("prompt", () => new AsyncLocalStorage<PromptRef>());

/** The prompt of the innermost prompt block in the current async context, if any. */
export function currentPrompt(): PromptRef | undefined {
  return storage.getStore();
}

// C0 and C1 control characters, as the server counts them.
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/u;

function label(value: unknown, limit: number): string | undefined {
  if (typeof value !== "string") {
    return undefined;
  }

  const text = value.trim();
  return text.length > 0 && text.length <= limit && !CONTROL.test(text) ? text : undefined;
}

function version(value: unknown): string | undefined {
  // A whole number is a version too, sent as its digits.
  if (typeof value === "number") {
    return Number.isSafeInteger(value) && value >= 0 ? String(value) : undefined;
  }

  return label(value, MAX_VERSION_LENGTH);
}

/**
 * The prompt a block records, or `undefined` when the name is unusable. A version
 * that is not a short label or a whole number is left out. Neither throws: a bad
 * label must not break the application, and the server ignores it anyway.
 */
export function makePrompt(name: unknown, rawVersion?: unknown): PromptRef | undefined {
  const kept = label(name, MAX_NAME_LENGTH);
  if (kept === undefined) {
    log.warn(
      `a prompt name must be text of 1 to ${MAX_NAME_LENGTH} characters without control characters; calls in this block record no prompt`,
    );
    return undefined;
  }

  if (rawVersion === undefined || rawVersion === null) {
    return { name: kept };
  }

  const keptVersion = version(rawVersion);
  if (keptVersion === undefined) {
    log.warn(`a prompt version must be text of 1 to ${MAX_VERSION_LENGTH} characters or a whole number; prompt "${kept}" records none`);
    return { name: kept };
  }

  return { name: kept, version: keptVersion };
}

/**
 * Runs `fn` with `prompt` as the current prompt, across `await`. Without a usable
 * prompt `fn` runs in the enclosing block's prompt, if any.
 */
export function runInPrompt<T>(prompt: PromptRef | undefined, fn: () => T): T {
  return prompt === undefined ? fn() : storage.run(prompt, fn);
}
