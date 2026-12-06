# Ingest API

The SDKs use this endpoint; you only need it to write an SDK or to send spans
from a language without one.

```
POST /v1/spans
Authorization: Bearer pk_<prefix>_<secret>
Content-Type: application/json
Content-Encoding: gzip            (optional)
```

The API authenticates the key, validates and size-checks the batch, queues it,
and answers `202 Accepted`. Storage happens asynchronously, usually within a
second. The project is always the one the API key belongs to — a request cannot
name a project.

## Example

```bash
curl https://pulse.example.com/v1/spans \
  -H "Authorization: Bearer $PULSE_API_KEY" \
  -H "Content-Type: application/json" \
  -d '{
    "spans": [{
      "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
      "spanId": "00f067aa0ba902b7",
      "kind": "llm",
      "name": "chat.completions",
      "startedAt": "2026-12-02T12:00:00.000Z",
      "endedAt": "2026-12-02T12:00:01.250Z",
      "status": "ok",
      "provider": "openai",
      "model": "gpt-4.1",
      "inputTokens": 812,
      "outputTokens": 164,
      "input": {"messages": [{"role": "user", "content": "Where is my order?"}]},
      "output": {"content": "It ships tomorrow."},
      "trace": {"name": "answer_ticket", "userRef": "user-42", "tags": ["support"]}
    }]
  }'
```

```json
HTTP/1.1 202 Accepted

{"accepted": 1}
```

## Body

`{"spans": [ … ]}` with 1 to **500** spans. Unknown fields anywhere are rejected.

| Field | Type | Required | Rules |
|---|---|---|---|
| `traceId` | string | yes | 32 hex characters (W3C trace id), not all zeros |
| `spanId` | string | yes | 16 hex characters (W3C span id), not all zeros, unique within its trace in the batch |
| `parentSpanId` | string | no | 16 hex characters, different from `spanId` |
| `kind` | string | yes | `llm`, `tool`, `retrieval`, `chain` or `agent` |
| `name` | string | yes | 1–256 characters, no control characters |
| `startedAt`, `endedAt` | string | yes | RFC 3339 timestamps; `endedAt ≥ startedAt`; at most 24 h long; `startedAt` within the last 7 days; `endedAt` at most 5 min in the future |
| `status` | string | yes | `ok` or `error` |
| `errorMessage` | string | no | Longer than 4096 characters is truncated |
| `provider` | string | no | 1–64 printable ASCII characters without spaces; stored lowercase |
| `model` | string | no | 1–128 printable ASCII characters without spaces |
| `inputTokens`, `outputTokens` | integer | no | 0 – 10 000 000 |
| `input`, `output` | any JSON | no | Larger than 32 KiB is replaced by `{"pulseTruncated": true, "originalBytes": n, "preview": "…"}` |
| `attributes` | object | no | At most 64 properties and 16 KiB |
| `trace` | object | no | Trace-level fields, usually sent with the root span (below) |

`trace`:

| Field | Type | Rules |
|---|---|---|
| `name` | string | 1–256 characters |
| `userRef`, `sessionRef` | string | 1–256 characters; your own identifiers, never e-mail addresses |
| `tags` | string[] | At most 20 tags of 1–64 characters; duplicates are removed |
| `metadata` | object | At most 64 properties and 8 KiB |

Cost is not sent: workers compute it from `provider`, `model` and the token
counts with the price table in force when the span started.

## Limits

| Limit | Value |
|---|---|
| Body size | 1 MiB as sent **and** after gzip decompression |
| Spans per request | 500 |
| JSON nesting depth | 32 |
| Requests per API key | 100 burst, 50/s sustained (configurable) |
| Requests per client IP | 200 burst, 100/s sustained (configurable) |
| Failed authentications per client IP | 10 per minute; further attempts get `429` without being checked |

## Guard state

```
GET /v1/guard
Authorization: Bearer pk_<prefix>_<secret>
```

The Budget Guard state of the key's project, which the SDK fetches in the
background every `refreshSeconds` and applies to model calls
([decision 0026](../decisions/0026-budget-guard.md)). Like ingest, it reads
only Redis, never the database.

```json
200 {
  "active": true, "state": "exceeded", "period": "day", "policy": "downgrade",
  "spentUsd": 25.37, "limitUsd": 25,
  "downgrades": [ { "provider": "openai", "from": "gpt-4.1", "to": "gpt-4.1-mini" } ],
  "evaluatedAt": "2026-12-06T12:00:30+00:00", "refreshSeconds": 30
}
```

- Apply `policy` only while `state` is `exceeded`. `spentUsd` and `limitUsd`
  belong to `period`, the day or month that set the state.
- `active: false` means there is nothing to apply: the project has no budget,
  it has not been evaluated yet, or the worker has stopped evaluating it
  (entries expire after two minutes). Carry on as normal.
- Workers re-evaluate every 30 seconds, and saving a budget applies it at once,
  so a change reaches an SDK within about a minute. Budget Guard is a brake, not
  a hard quota: a burst can overshoot a limit within that minute.
- Rate limits are the same as for ingest, counted separately. An unreachable
  Pulse, `429` or `503` should leave the app running (fail open) unless it chose
  otherwise.

## Responses and retries

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem documents
(`application/problem+json`) with a stable `code`. Retry only what can succeed
later, and honour `Retry-After`.

| Status | `code` | Retry? |
|---|---|---|
| 202 | — | — |
| 400 | `invalid_json`, `invalid_gzip`, `validation_failed` | No: fix the batch |
| 401 | `unauthorized` | No: check the key |
| 413 | `payload_too_large` | No: send smaller batches |
| 415 | `unsupported_media_type` | No |
| 429 | `rate_limited`, `backpressure`, `too_many_auth_failures` | Yes, after `Retry-After` |
| 503 | `unavailable` | Yes, after `Retry-After` |

### `unauthorized`

No key was sent, or the key is malformed, unknown or revoked. The
`WWW-Authenticate` header follows RFC 6750. Revoking a key takes effect within
60 seconds.

### `too_many_auth_failures`

This client address sent too many invalid keys recently. Further requests from
it are refused without checking the key until the budget refills.

### `rate_limited`

Too many requests for this API key or client address. Keep the batch and retry
after `Retry-After` seconds.

### `backpressure`

Pulse is processing a backlog. Nothing was stored; keep the batch and retry
after `Retry-After` seconds. Pulse never drops accepted data to make room.

### `unsupported_media_type`

Send `Content-Type: application/json` and, optionally, `Content-Encoding: gzip`.

### `payload_too_large`

The body is larger than 1 MiB before or after decompression. Send smaller
batches; the SDKs flush at 100 spans or 2 seconds, well below the limit.

### `invalid_json`

The body is not valid JSON, has a value of the wrong type, or contains a field
the contract does not define. `detail` names the JSON path.

### `invalid_gzip`

`Content-Encoding: gzip` was sent but the body is not valid gzip.

### `validation_failed`

The JSON is well-formed but breaks a rule above. `errors` maps each JSON path
(for example `spans[3].endedAt`) to its problems; nothing from the batch was
stored.

### `unavailable`

A Pulse data store is temporarily unreachable. Retry after `Retry-After`.
