/**
 * Privacy Shield: masks personal data and secrets in captured content before it
 * leaves the app (docs/decisions/0014-privacy-shield-in-the-sdk.md).
 *
 * Each detected value is replaced by a placeholder such as `<email:kfbnoaedlh>`.
 * The letters are an HMAC of the value under a key known only to the
 * application, so the same value always gets the same placeholder while the
 * original cannot be recovered. Detectors, checks and key derivation match the
 * Python SDK, so both give a value the same placeholder.
 */

import { Buffer } from "node:buffer";
import { createHmac, randomBytes } from "node:crypto";
import { log } from "./log.js";
import type { Counts, Json, Masking } from "./wire.js";

/** Built-in detectors, in the order they run: secrets first, because they contain digits and `@`. */
export const DETECTORS = ["secret", "jwt", "email", "iban", "card", "phone"] as const;
export type Detector = (typeof DETECTORS)[number];

export interface PrivacyShieldOptions {
  /** Built-in detectors to use; all of them by default. */
  detect?: readonly Detector[];
  /** Extra patterns by name, such as `{ order: /ORD-\d{6}/ }`; names are lowercase letters, digits or `_`. */
  patterns?: Readonly<Record<string, RegExp | string>>;
  /**
   * The HMAC key for placeholders. Set it (or `PULSE_PRIVACY_KEY`) to keep
   * placeholders stable when the API key is rotated; by default it is derived
   * from the API key, which Pulse itself never stores.
   */
  key?: string | Uint8Array;
  /** Applied to every captured string after masking. If it throws, the string is dropped. */
  redact?: (text: string) => string;
}

const KIND_NAME = /^[a-z][a-z0-9_]{0,31}$/;
const PLACEHOLDER_LETTERS = "abcdefghijklmnop"; // one letter per hex digit: placeholders never contain digits
const PLACEHOLDER_LENGTH = 10;
const MIN_LENGTH = 6; // nothing shorter can contain a detectable value
const KEY_CONTEXT = Buffer.from("pulse-privacy-shield-v1\u0000", "utf8");

const SECRET = new RegExp(
  "-----BEGIN [A-Z ]*PRIVATE KEY-----[\\s\\S]{1,8192}?-----END [A-Z ]*PRIVATE KEY-----" +
    "|(?<![A-Za-z0-9_-])(?:" +
    "sk-(?:ant-|proj-|svcacct-|admin-)?[A-Za-z0-9_-]{20,}" + // OpenAI, Anthropic
    "|(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,}" + // Stripe secret and restricted keys
    "|pk_[a-z2-7]{10}_[a-z2-7]{52}" + // Pulse ingest keys
    "|(?:AKIA|ASIA)[0-9A-Z]{16}" + // AWS access key ids
    "|gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{40,}" + // GitHub
    "|glpat-[A-Za-z0-9_-]{20,}" + // GitLab
    "|xox[abposr]-[A-Za-z0-9-]{10,}" + // Slack
    "|AIza[0-9A-Za-z_-]{35}" + // Google API keys
    ")(?![A-Za-z0-9_-])",
  "g",
);
const JWT = /(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}/g;
const EMAIL = /(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@(?:[A-Za-z0-9-]{1,63}\.)+[A-Za-z]{2,24}(?![A-Za-z0-9-])/g;
const IBAN = /(?<![A-Za-z0-9])[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,4})?(?![A-Za-z0-9])/g;
const CARD = /(?<![\d.-])\d(?:[ -]?\d){12,18}(?!\d)/g;
// Python's \w covers letters and digits of every script; [\p{L}\p{N}_] is its counterpart here.
const PHONE = new RegExp(
  "(?<![\\p{L}\\p{N}_+])(?:\\+|00)[1-9]\\d{0,2}(?:[ .-]?\\(?\\d{1,4}\\)?){2,5}(?!\\d)" + // international
    "|(?<![\\p{L}\\p{N}_])\\(\\d{3}\\) ?\\d{3}[ .-]\\d{4}(?!\\d)" + // (555) 123-4567
    "|(?<![\\p{L}\\p{N}_.-])\\d{3}[ .-]\\d{3}[ .-]\\d{4}(?![\\d.-])", // 555-123-4567
  "gu",
);

interface DetectorRule {
  kind: string;
  pattern: RegExp;
  /** A substring every match contains: skips the regular expression for most strings. */
  hint: string | null;
  valid: (value: string) => boolean;
  normalise: (value: string) => string;
}

const always = () => true;
const same = (value: string) => value;
const digits = (value: string) => value.replace(/\D/g, "");

/** Whether a digit string passes the Luhn checksum used by payment cards. */
export function luhn(number: string): boolean {
  let total = 0;
  for (let position = 0; position < number.length; position++) {
    let digit = Number(number[number.length - 1 - position]);
    if (position % 2 === 1) {
      digit = digit > 4 ? digit * 2 - 9 : digit * 2;
    }

    total += digit;
  }

  return total % 10 === 0;
}

function card(value: string): boolean {
  // Issuer ranges start with 2-6; this keeps millisecond timestamps and ids from looking like cards.
  const number = digits(value);
  return number.length >= 13 && number.length <= 19 && "23456".includes(number[0]!) && new Set(number).size > 1 && luhn(number);
}

function secret(value: string): boolean {
  // Real keys are random and contain digits; "sk-learn-compatible-..." is prose.
  return value.includes("PRIVATE KEY") || /\d/.test(value);
}

const ibanNormal = (value: string) => value.replaceAll(" ", "").toUpperCase();

/** ISO 13616: move the first four characters to the end, letters to numbers, mod 97 == 1. */
function iban(value: string): boolean {
  const compact = ibanNormal(value);
  if (compact.length < 15 || compact.length > 34) {
    return false;
  }

  let rest = 0;
  for (const character of compact.slice(4) + compact.slice(0, 4)) {
    for (const digit of String(Number.parseInt(character, 36))) {
      rest = (rest * 10 + Number(digit)) % 97;
    }
  }

  return rest === 1;
}

function phone(value: string): boolean {
  const count = digits(value).length;
  return count >= 7 && count <= 15;
}

function phoneNormal(value: string): string {
  const number = digits(value);
  return value.trimStart().startsWith("00") ? number.slice(2) : number;
}

const BUILT_IN: Readonly<Record<Detector, DetectorRule>> = {
  secret: { kind: "secret", pattern: SECRET, hint: null, valid: secret, normalise: same },
  jwt: { kind: "jwt", pattern: JWT, hint: "eyJ", valid: always, normalise: same },
  email: { kind: "email", pattern: EMAIL, hint: "@", valid: always, normalise: (value) => value.toLowerCase() },
  iban: { kind: "iban", pattern: IBAN, hint: null, valid: iban, normalise: ibanNormal },
  card: { kind: "card", pattern: CARD, hint: null, valid: card, normalise: digits },
  phone: { kind: "phone", pattern: PHONE, hint: null, valid: phone, normalise: phoneNormal },
};

function increment(counts: Counts, name: string): void {
  const count = counts[name];
  counts[name] = (typeof count === "number" ? count : 0) + 1;
}

/** Checks options as soon as they are given, so a typo fails at start-up rather than leaking data later. */
export function checkShield(options: PrivacyShieldOptions): void {
  for (const kind of options.detect ?? []) {
    if (!(DETECTORS as readonly string[]).includes(kind)) {
      throw new RangeError(`unknown detector "${kind}"; choose from ${DETECTORS.join(", ")}`);
    }
  }

  for (const name of Object.keys(options.patterns ?? {})) {
    if (!KIND_NAME.test(name)) {
      throw new RangeError(`pattern name "${name}" must be lowercase letters, digits or _ (at most 32)`);
    }
  }
}

/** A compiled Privacy Shield with its key: masks strings and counts what it masked. */
export class Masker implements Masking {
  private readonly key: Buffer;
  private readonly redact: ((text: string) => string) | undefined;
  private readonly detectors: DetectorRule[];

  constructor(shield: PrivacyShieldOptions, options: { key?: string | Uint8Array | undefined; apiKey?: string | undefined } = {}) {
    checkShield(shield);
    this.key = keyMaterial(shield.key ?? options.key, options.apiKey);
    this.redact = shield.redact;
    const selected = new Set<string>(shield.detect ?? DETECTORS);
    this.detectors = DETECTORS.filter((kind) => selected.has(kind)).map((kind) => BUILT_IN[kind]);
    for (const [name, pattern] of Object.entries(shield.patterns ?? {})) {
      const source = typeof pattern === "string" ? new RegExp(pattern) : pattern;
      const flags = source.flags.includes("g") ? source.flags : `${source.flags}g`;
      this.detectors.push({ kind: name, pattern: new RegExp(source.source, flags), hint: null, valid: always, normalise: same });
    }
  }

  /** `text` with every detected value replaced; `counts["pulse.privacy.<kind>"]` goes up by one for each. */
  mask(text: string, counts: Counts): string {
    let masked = text;
    if (masked.length >= MIN_LENGTH) {
      for (const detector of this.detectors) {
        if (detector.hint === null || masked.includes(detector.hint)) {
          masked = masked.replace(detector.pattern, (value) => {
            if (!detector.valid(value)) {
              return value;
            }

            increment(counts, `pulse.privacy.${detector.kind}`);
            return this.placeholder(detector.kind, detector.normalise(value));
          });
        }
      }
    }

    if (this.redact === undefined) {
      return masked;
    }

    try {
      return this.redact(masked);
    } catch (error) {
      log.warn("the redact hook failed; the string is dropped", error);
      increment(counts, "pulse.privacy.redact_failed");
      return "<redact failed>";
    }
  }

  /** Masks every string in a JSON value (keys are left alone). */
  maskTree(value: Json, counts: Counts): Json {
    if (typeof value === "string") {
      return this.mask(value, counts);
    }

    if (Array.isArray(value)) {
      return value.map((item) => this.maskTree(item, counts));
    }

    if (value !== null && typeof value === "object") {
      const masked: { [key: string]: Json } = {};
      for (const [key, item] of Object.entries(value)) {
        masked[key] = this.maskTree(item, counts);
      }

      return masked;
    }

    return value;
  }

  placeholder(kind: string, value: string): string {
    const digest = createHmac("sha256", this.key).update(`${kind}\u0000${value}`, "utf8").digest("hex");
    let letters = "";
    for (const character of digest.slice(0, PLACEHOLDER_LENGTH)) {
      letters += PLACEHOLDER_LETTERS[Number.parseInt(character, 16)];
    }

    return `<${kind}:${letters}>`;
  }
}

function keyMaterial(explicit: string | Uint8Array | undefined, apiKey: string | undefined): Buffer {
  if (explicit !== undefined && explicit.length > 0) {
    return typeof explicit === "string" ? Buffer.from(explicit, "utf8") : Buffer.from(explicit);
  }

  if (apiKey) {
    // A subkey, never the API key itself: placeholders must not help anyone guess it.
    return createHmac("sha256", apiKey).update(KEY_CONTEXT).digest();
  }

  return randomBytes(32); // nothing is sent without an API key; stable within the process
}

/** The masker for a configuration, or `null` when Privacy Shield is off. */
export function buildMasker(
  privacy: boolean | PrivacyShieldOptions,
  options: { key?: string | undefined; apiKey?: string | undefined },
): Masker | null {
  if (privacy === false) {
    return null;
  }

  return new Masker(privacy === true ? {} : privacy, options);
}
