/**
 * Keeping spans inside the ingest contract (docs/api/ingest.md).
 *
 * The API rejects a whole batch when one span breaks a rule, so the SDK enforces
 * the rules itself: one oddly named span or one deeply nested prompt must never
 * cost the other spans in its batch.
 */

import { Buffer } from "node:buffer";
import { log } from "./log.js";

export type Json = null | boolean | number | string | Json[] | { [key: string]: Json };

/** Counts Privacy Shield adds to: a span's attributes. */
export type Counts = Record<string, unknown>;

/** What content capture needs from Privacy Shield. */
export interface Masking {
  mask(text: string, counts: Counts): string;
  maskTree(value: Json, counts: Counts): Json;
}

/** `input` and `output` above this size are replaced by a truncation marker, as the API would. */
export const MAX_CONTENT_BYTES = 32 * 1024;

/** A request body stays below the API's 1 MiB limit (before and after gzip). */
export const MAX_BODY_BYTES = 1_000_000;

const MAX_DEPTH = 20; // the API allows 32 levels for the whole body; a span's content starts at level 4
const PREVIEW_CHARS = 1024;
const LONGEST_MASKED_VALUE = 9 * 1024; // a PEM private key block, the longest value Privacy Shield detects
const MAX_ATTRIBUTES = 64;
const MAX_ATTRIBUTE_BYTES = 16 * 1024;
const MAX_ATTRIBUTE_TEXT = 1024;
const MAX_METADATA = 64;
const MAX_METADATA_BYTES = 8 * 1024;
const MAX_TAGS = 20;
const MAX_TAG_LENGTH = 64;
const MAX_TOKENS = 10_000_000;

const CONTROL = /[\u0000-\u001f\u007f-\u009f]/g;
const NOT_TOKEN = /[^\x21-\x7e]/g;

export const byteLength = (text: string): number => Buffer.byteLength(text, "utf8");

/** The first `max` UTF-16 units of `text`, never ending in half a surrogate pair. */
export function cut(text: string, max: number): string {
  if (text.length <= max) {
    return text;
  }

  const end = /[\ud800-\udbff]/.test(text.charAt(max - 1)) ? max - 1 : max;
  return text.slice(0, end);
}

function isPlainObject(value: object): boolean {
  const prototype = Object.getPrototypeOf(value) as unknown;
  return prototype === Object.prototype || prototype === null;
}

/**
 * A JSON-safe deep copy of `value`. Copying at capture time means later changes
 * to the caller's objects (a chat history that keeps growing) never leak into
 * the span. Strings are made well-formed, cycles become "[Circular]", binary data
 * its size; `undefined` and functions are left out of objects, as JSON.stringify does.
 */
export function toJson(value: unknown, depth = 0, ancestors: Set<object> = new Set()): Json | undefined {
  switch (typeof value) {
    case "string":
      return value.toWellFormed();
    case "boolean":
      return value;
    case "number":
      return Number.isFinite(value) ? value : String(value);
    case "bigint":
    case "symbol":
      return value.toString();
    case "undefined":
    case "function":
      return undefined;
  }

  if (value === null) {
    return null;
  }

  const object = value as object;
  if (depth >= MAX_DEPTH) {
    return "…";
  }

  if (ancestors.has(object)) {
    return "[Circular]";
  }

  if (object instanceof Date) {
    return Number.isFinite(object.getTime()) ? object.toISOString() : String(object);
  }

  if (object instanceof ArrayBuffer || ArrayBuffer.isView(object)) {
    return `<${object.byteLength} bytes>`;
  }

  ancestors.add(object);
  try {
    if (Array.isArray(object) || object instanceof Set) {
      return Array.from(object as Iterable<unknown>, (item) => toJson(item, depth + 1, ancestors) ?? null);
    }

    const copy: { [key: string]: Json } = {};
    if (object instanceof Map) {
      for (const [key, item] of object) {
        const json = toJson(item, depth + 1, ancestors);
        if (json !== undefined) {
          copy[String(key)] = json;
        }
      }

      return copy;
    }

    if (object instanceof Error) {
      return { name: object.name, message: object.message.toWellFormed() };
    }

    const toJSON = (object as { toJSON?: unknown }).toJSON;
    if (typeof toJSON === "function") {
      try {
        return toJson(toJSON.call(object), depth + 1, ancestors);
      } catch {
        log.debug(`toJSON failed for ${object.constructor?.name ?? "an object"}`);
      }
    }

    // Class instances keep their public fields only, like the Python SDK.
    const plain = isPlainObject(object);
    for (const [key, item] of Object.entries(object)) {
      if (!plain && key.startsWith("_")) {
        continue;
      }

      const json = toJson(item, depth + 1, ancestors);
      if (json !== undefined) {
        copy[key] = json;
      }
    }

    return copy;
  } finally {
    ancestors.delete(object);
  }
}

/**
 * Captured `input`/`output`: a JSON-safe copy, masked by Privacy Shield (masked
 * values are counted into `counts`), and replaced by a marker with a masked
 * preview when larger than 32 KiB.
 */
export function content(value: unknown, masking: Masking | null, counts: Counts): Json {
  let copy: Json;
  let encoded: string;
  try {
    copy = toJson(value) ?? null;
    encoded = JSON.stringify(copy);
  } catch (error) {
    log.debug(`could not capture content (${String(error)})`);
    return null;
  }

  const size = byteLength(encoded);
  if (size <= MAX_CONTENT_BYTES) {
    return masking === null ? copy : masking.maskTree(copy, counts);
  }

  const preview = cut(maskedStart(encoded, PREVIEW_CHARS, masking, counts), PREVIEW_CHARS);
  return { pulseTruncated: true, originalBytes: size, preview };
}

/**
 * The start of `text`, masked: at least its first `length` characters, or all of it.
 * Only as much is masked as that needs, however long `text` is. A value cut off at the
 * end of the masked window is not detected, so the window grows until that unmasked
 * tail lies beyond `length`, even after masking has shortened the text in front of it.
 */
export function maskedStart(text: string, length: number, masking: Masking | null, counts: Counts): string {
  if (masking === null) {
    return text;
  }

  for (let window = 16 * 1024; ; window *= 2) {
    const scratch: Counts = {};
    const masked = masking.mask(text.slice(0, window), scratch);
    if (window >= text.length || masked.length - LONGEST_MASKED_VALUE >= length) {
      for (const [key, count] of Object.entries(scratch)) {
        counts[key] = (typeof counts[key] === "number" ? (counts[key] as number) : 0) + (count as number);
      }

      return masked;
    }
  }
}

/**
 * `text` without any run of `character` at its start and end (or only at its
 * end). A loop rather than a regular expression: the text comes from outside,
 * and a pattern such as /x+$/ takes quadratic time on a long run of x.
 */
export function trimCharacter(text: string, character: string, side: "both" | "end" = "both"): string {
  let start = 0;
  let end = text.length;
  while (side === "both" && start < end && text[start] === character) {
    start += 1;
  }

  while (end > start && text[end - 1] === character) {
    end -= 1;
  }

  return text.slice(start, end);
}

/** A free-text field without control characters, cut to `max`; `undefined` when empty. */
export function text(value: unknown, max: number): string | undefined {
  if (value === null || value === undefined) {
    return undefined;
  }

  const cleaned = cut(String(value).toWellFormed().replace(CONTROL, " ").trim(), max);
  return cleaned === "" ? undefined : cleaned;
}

/** An identifier of printable ASCII without spaces (provider, model); `undefined` when empty. */
export function token(value: unknown, max: number): string | undefined {
  if (value === null || value === undefined) {
    return undefined;
  }

  const cleaned = trimCharacter(String(value).trim().replace(NOT_TOKEN, "-").slice(0, max), "-");
  return cleaned === "" ? undefined : cleaned;
}

/** A token count the API accepts, or `undefined`. */
export function tokenCount(value: unknown): number | undefined {
  return typeof value === "number" && Number.isInteger(value) && value >= 0 ? Math.min(value, MAX_TOKENS) : undefined;
}

type Scalar = string | number | boolean | null;

function scalar(value: unknown): Scalar {
  if (value === null || value === undefined) {
    return null;
  }

  if (typeof value === "boolean") {
    return value;
  }

  if (typeof value === "number") {
    return Number.isFinite(value) ? value : String(value);
  }

  return cut(String(value).toWellFormed(), MAX_ATTRIBUTE_TEXT);
}

/** At most 64 scalar attributes within 16 KiB; later ones are dropped first. */
export function attributes(values: Record<string, unknown>): Record<string, Scalar> | undefined {
  const kept: Record<string, Scalar> = {};
  let count = 0;
  let size = 2;
  for (const [key, raw] of Object.entries(values)) {
    if (count === MAX_ATTRIBUTES) {
      break;
    }

    const name = text(key, 128);
    if (name === undefined) {
      continue;
    }

    const value = scalar(raw);
    const entry = byteLength(JSON.stringify({ [name]: value }));
    if (size + entry > MAX_ATTRIBUTE_BYTES) {
      continue;
    }

    kept[name] = value;
    count += 1;
    size += entry;
  }

  return count === 0 ? undefined : kept;
}

/** Trace metadata: at most 64 JSON-safe properties within 8 KiB; later ones are dropped first. */
export function metadata(values: Record<string, unknown>): Record<string, Json> | undefined {
  const kept: Record<string, Json> = {};
  let count = 0;
  let size = 2;
  for (const [key, raw] of Object.entries(values)) {
    if (count === MAX_METADATA) {
      break;
    }

    const value = toJson(raw, 4) ?? null;
    const entry = byteLength(JSON.stringify({ [key]: value }));
    if (size + entry > MAX_METADATA_BYTES) {
      continue;
    }

    kept[key] = value;
    count += 1;
    size += entry;
  }

  return count === 0 ? undefined : kept;
}

/** At most 20 distinct tags of 1-64 characters. */
export function tags(values: Iterable<unknown>): string[] | undefined {
  const kept: string[] = [];
  for (const value of values) {
    const tag = text(value, MAX_TAG_LENGTH);
    if (tag !== undefined && !kept.includes(tag)) {
      kept.push(tag);
      if (kept.length === MAX_TAGS) {
        break;
      }
    }
  }

  return kept.length === 0 ? undefined : kept;
}
