# 0009. Ingest API key design

- **Status:** accepted
- **Date:** 2026-12-02

## Context

The brief requires keys of the form `pk_<prefix>_<secret>`, stored as Argon2id
hashes, shown once, revocable, scoped to a project, with `last_used_at` and
constant-time comparison. Argon2id is deliberately expensive (tens of
milliseconds and ~19 MiB per verification), while the ingest API must answer in
well under 20 ms at p99 and must not touch PostgreSQL on the hot path.

## Decision

- **Format:** `pk_` + 10 base32 characters of prefix (50 random bits, a public
  lookup id) + `_` + 52 base32 characters of secret (256 random bits). Lowercase
  RFC 4648 base32 has no `_`, so parsing is unambiguous; keys are safe in URLs,
  shells and environment variables, and a fixed length makes malformed input
  cheap to reject before any I/O.
- **Storage:** the prefix in clear (unique index) and the secret as an Argon2id
  PHC string — `$argon2id$v=19$m=19456,t=2,p=1$<salt>$<hash>` (OWASP baseline).
  Verification reads the parameters from the stored string, so costs can be
  raised later without invalidating existing keys; out-of-bounds parameters
  (a tampered row) never verify. Comparison uses `FixedTimeEquals`.
- **Hot path:** a verified key is cached for 60 seconds under the SHA-256 of
  the full key — never the key itself — together with its project and
  retention class. Concurrent cache misses for the same key share one Argon2id
  computation. `last_used_at` is written at most once a minute, on a cache
  miss.
- **Revocation** takes effect within one cache period (≤ 60 s). Revocation and
  every other key operation take the project id and filter by it, so a member
  of one project cannot revoke another project's key by guessing its id.
- **Failures are not cached.** Unknown prefixes cost one indexed lookup; wrong
  secrets cost one Argon2id computation. The ingest endpoint rate-limits
  authentication failures per client IP to keep that from becoming a
  denial-of-service lever (next pull request).

## Consequences

- With 256-bit random secrets, Argon2id is defence in depth: a leaked database
  does not yield usable keys even with GPU brute force.
- Steady-state ingest does no database work for authentication; a fleet of
  API instances verifies each key about once a minute per instance.
- A revoked key may keep working for up to a minute. Instant revocation
  (publishing evictions over Redis) is tracked in the threat model's residual
  risks.
