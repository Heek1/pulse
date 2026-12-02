# 0010. Ingest endpoint design

- **Status:** accepted
- **Date:** 2026-12-02

## Context

`POST /v1/spans` is Pulse's largest attack surface: anyone on the internet can
reach it, and every byte of a batch is chosen by the sender. It must also be
fast (it never touches PostgreSQL) and kind to SDKs, which need to know exactly
when to retry.

## Decision

- **Order of checks, cheapest first:** authentication (cached; decision 0009) →
  rate limits → media type and encoding → size → parse → validate → enqueue.
  A rejected request does as little work as possible.
- **Tenant identity comes only from the key.** The authentication handler turns
  the key into claims (project, key, retention); the request schema has no
  project field, and unknown fields anywhere are rejected, so a client cannot
  even try to address another project.
- **Size is enforced while streaming.** A counting stream wraps the raw body and
  another wraps the gzip output, each stopping at 1 MiB, so a gzip bomb never
  expands in memory. Kestrel's own body limit is set to the same value.
- **Validation reports everything at once** with JSON paths (capped at 50
  messages) and normalises the batch (UTC times, lowercase provider, deduplicated
  tags). Oversized `input`/`output` are **truncated with a marker**, not
  rejected: losing a prompt's tail is better than losing the batch.
- **Rate limiting is a Redis token bucket** evaluated atomically for several
  buckets (per key and per client IP) in one Lua script using Redis server time,
  so all API instances share one budget. A separate per-IP budget of failed
  authentications is *checked before* verification and *charged after* a
  failure, so key guessing cannot burn Argon2id CPU.
- **Backpressure instead of loss:** the stream append is a Lua script that
  refuses (`429 backpressure`) when the backlog exceeds `MaxBacklog`. The stream
  is never trimmed by length; workers trim only what they have acknowledged.
- **Errors are RFC 9457 problem documents** with a stable `code` and a `type`
  URL into `docs/api/ingest.md`; `Retry-After` is set on every retryable
  response (429, 503). Data-store outages map to `503`, never to a `500` with
  details.
- **Redis keys share a configurable prefix** (`Pulse:Redis:KeyPrefix`), so
  several installations — or parallel test runs — can share one Redis.

## Consequences

- The per-IP budgets assume `RemoteIpAddress` is the real client. Behind a
  reverse proxy, forwarded headers must be configured for trusted proxies only
  (tracked for the deployment milestone); until then, limits apply per proxy.
- Every request costs two or three Redis round trips (auth-failure check, rate
  limits, append). They are sub-millisecond on a local network and keep the
  database off the hot path.
