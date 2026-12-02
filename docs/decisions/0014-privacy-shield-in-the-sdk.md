# 0014. Privacy Shield in the SDK

- **Status:** accepted
- **Date:** 2026-12-03

## Context

Prompts and outputs routinely contain customer e-mail addresses, phone numbers,
payment details and secrets pasted by users. The threat model's first
information-disclosure risk is that this content leaves the customer's app. The
brief asks for masking of emails, phones, IBANs, Luhn-checked card numbers, API
keys, JWTs and custom patterns *in the SDK*, with deterministic HMAC placeholders
per project so traces stay debuggable.

## Decision

- **On by default.** Content capture is on by default, so masking must be too;
  turning it off is one argument (`privacy=False` / `PULSE_PRIVACY=false`).
- **Where:** on the copy taken at capture time (decision 0013's snapshot), never
  on the request the app sends. It covers `input`, `output`, error messages, text
  attributes, `userRef`/`sessionRef`, tags and trace metadata. Span names are
  left alone: they come from code, not from users.
- **Detectors**, in order: secrets (known key formats and PEM private keys),
  JWTs, e-mails, IBANs (ISO 13616 mod-97), cards (13–19 digits, issuer digit
  2–6, Luhn), phones (international `+`/`00` with 7–15 digits, North American
  formats). Validators keep false positives low; when unsure (a near-IBAN that
  looks like a phone number), masking more is the safe failure.
- **Placeholders** are `<kind:` + 10 letters `>`: HMAC-SHA256 of the normalised
  value (lower-cased e-mail, digits of a phone or card, compact IBAN), written
  with the letters a–p so that no detector can match a placeholder again.
  40 bits keep collisions rare below about a million distinct values per kind.
- **Key:** `PrivacyShield(key=...)` or `PULSE_PRIVACY_KEY` if set; otherwise
  derived from the API key as HMAC-SHA256(API key, fixed context), a
  one-call key derivation in the style of NIST SP 800-108: the API key is
  random (260 bits), so a slow password hash would add nothing. Pulse stores only an
  Argon2id hash of API keys, so whoever can read traces (including Pulse
  operators) cannot brute-force low-entropy values such as phone numbers. The
  cost of the default: rotating the API key changes placeholders, which is why
  the explicit key exists.
- **Counts, not values:** each masked value increments `pulse.privacy.<kind>` on
  its span, which is what the Privacy Shield dashboard (Milestone 5) aggregates.
- **Large content:** above 32 KiB only a 1 KiB preview is sent, so only the
  preview is masked. The masked window grows until any value cut off at its
  end lies beyond the preview, even after masking has shortened the text in front
  of it (a test proves the single-pass version leaked).
- **`redact` hook** runs last on every string; if it raises, the string is
  replaced by `<redact failed>`. Privacy fails closed.

## Consequences

- Free-text personal data (names, street addresses) is not detected; the README
  says so and offers custom patterns, `redact` and `capture_content=False`.
- Masking costs a few regular-expression passes over at most 32 KiB per captured
  value, and nothing for unsampled traces or while Pulse is not configured.
- The TypeScript SDK (Milestone 6) must implement the same detectors and the same
  placeholder function so that one customer gets one placeholder across both
  SDKs; the Python test vectors are the reference.
