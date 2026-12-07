import { describe, expect, it } from "vitest";
import { buildMasker, Masker, luhn } from "../src/privacy.js";

// Secrets are assembled at runtime so that secret scanners do not flag this file
// (as in sdk/python/tests/test_privacy.py). None of them is real.
const OPENAI_KEY = "sk-" + "proj-abcdefghij0123456789ABCD";
const AWS_ID_WITHOUT_DIGITS = "AK" + "IAABCDEFGHIJKLMNOP"; // the secret check wants a digit, so this one is kept
const JWT = ["eyJhbGciOiJIUzI1NiJ9", "eyJzdWIiOiIxMjM0NTY3ODkwIn0", "dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U"].join(".");

// Inputs and placeholders computed by the Python SDK under the key "test-key": a
// value masked by either SDK gets the same placeholder under the same key.
const VECTORS: Array<[string, string, Record<string, number>]> = [
  ["Write to Jane.Doe@Example.com today", "Write to <email:hcnhbkijpj> today", { "pulse.privacy.email": 1 }],
  ["card 4111 1111 1111 1111 please", "card <card:aakodmboic> please", { "pulse.privacy.card": 1 }],
  [
    "call +44 20 7946 0958 or (555) 123-4567 or 555-123-4567",
    "call <phone:abkbcimlpg> or <phone:jjpkknkead> or <phone:jjpkknkead>",
    { "pulse.privacy.phone": 3 },
  ],
  ["IBAN GB82 WEST 1234 5698 7654 32 ok", "IBAN <iban:ohlkdeachm> ok", { "pulse.privacy.iban": 1 }],
  [`key ${OPENAI_KEY} and ${AWS_ID_WITHOUT_DIGITS}`, `key <secret:laojclikgj> and ${AWS_ID_WITHOUT_DIGITS}`, { "pulse.privacy.secret": 1 }],
  [`jwt ${JWT} end`, "jwt <jwt:clclkejbmj> end", { "pulse.privacy.jwt": 1 }],
  ["order 1700000000000 is a timestamp, 4111 1111 1111 1112 fails luhn", "order 1700000000000 is a timestamp, 4111 1111 1111 1112 fails luhn", {}],
  ["sk-learn-compatible-estimator-api is prose", "sk-learn-compatible-estimator-api is prose", {}],
];

describe("Privacy Shield", () => {
  const masker = new Masker({}, { key: "test-key" });

  it.each(VECTORS)("masks %j like the Python SDK", (input, expected, counts) => {
    const seen: Record<string, unknown> = {};
    expect(masker.mask(input, seen)).toBe(expected);
    expect(seen).toEqual(counts);
  });

  it("derives its key from the API key like the Python SDK", () => {
    const derived = new Masker({}, { apiKey: `pk_abcdefghij_${"a".repeat(52)}` });
    expect(derived.mask("mail jane@example.com", {})).toBe("mail <email:najkgkakbl>");
  });

  it("gives a value the same placeholder every time, whatever its case or spacing", () => {
    expect(masker.mask("JANE.DOE@example.COM", {})).toBe("<email:hcnhbkijpj>");
    expect(masker.mask("4111-1111-1111-1111", {})).toBe("<card:aakodmboic>");
  });

  it("uses only the detectors asked for, plus custom patterns", () => {
    const custom = new Masker({ detect: ["email"], patterns: { order: /ORD-\d{6}/ } }, { key: "test-key" });
    const counts: Record<string, unknown> = {};
    const masked = custom.mask("ORD-123456 for jane@example.com, card 4111 1111 1111 1111", counts);
    expect(masked).toMatch(/^<order:[a-p]{10}> for <email:[a-p]{10}>, card 4111 1111 1111 1111$/);
    expect(counts).toEqual({ "pulse.privacy.order": 1, "pulse.privacy.email": 1 });
  });

  it("applies the redact hook after masking, and drops the string if it throws", () => {
    const upper = new Masker({ redact: (text) => text.toUpperCase() }, { key: "test-key" });
    expect(upper.mask("Write to Jane.Doe@Example.com", {})).toBe("WRITE TO <EMAIL:HCNHBKIJPJ>");

    const broken = new Masker(
      {
        redact: () => {
          throw new Error("no");
        },
      },
      { key: "test-key" },
    );
    const counts: Record<string, unknown> = {};
    expect(broken.mask("anything at all", counts)).toBe("<redact failed>");
    expect(counts).toEqual({ "pulse.privacy.redact_failed": 1 });
  });

  it("masks every string in a JSON value, leaving keys alone", () => {
    const counts: Record<string, unknown> = {};
    const email = "Jane.Doe@Example.com";
    const masked = masker.maskTree({ [email]: [email, 1, null, { deep: `to ${email}` }] }, counts);
    expect(masked).toEqual({ [email]: ["<email:hcnhbkijpj>", 1, null, { deep: "to <email:hcnhbkijpj>" }] });
    expect(counts).toEqual({ "pulse.privacy.email": 2 });
  });

  it("rejects unknown detectors and bad pattern names at start-up", () => {
    expect(() => new Masker({ detect: ["passport" as never] })).toThrow(RangeError);
    expect(() => new Masker({ patterns: { "Bad Name": "x" } })).toThrow(RangeError);
  });

  it("is off when privacy is false", () => {
    expect(buildMasker(false, {})).toBeNull();
    expect(buildMasker(true, { key: "k" })).toBeInstanceOf(Masker);
  });

  it("checks card numbers with Luhn", () => {
    expect(luhn("4111111111111111")).toBe(true);
    expect(luhn("4111111111111112")).toBe(false);
  });
});
