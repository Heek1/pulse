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

### Prompt caching

Input read from or written to a provider's prompt cache is priced at its own
rate ([decision 0042](../decisions/0042-prompt-cache-pricing.md)). Send the
counts as `attributes`. Each is a part of `inputTokens`, which counts every
input token, cached or not:

| Attribute | Tokens |
|---|---|
| `gen_ai.usage.cache_read.input_tokens` | Read from the cache |
| `gen_ai.usage.cache_creation.input_tokens` | Written to the cache; `gen_ai.usage.cache_write.input_tokens` is read too |
| `pulse.usage.cache_creation.long_input_tokens` | The part of those written for the longer lifetime (Anthropic's 1 hour, OpenAI's 12 hours); `anthropic.usage.cache_creation.ephemeral_1h_input_tokens` is read too |

Counts are whole numbers from 0 to 10 000 000; other values are ignored. A
count larger than what is left of `inputTokens` is cut to fit. Pulse stores the
cached token counts with the span, and what the cache saved against the plain
input price; a call that only writes to the cache saves a negative amount.
Models without a cache price are charged the input price for cached tokens.
The `pulse.usage.cache_read_tokens` and `pulse.usage.cache_write_tokens`
attributes of SDK 0.1 are not read, because their `inputTokens` left the
cached tokens out for Anthropic.

### Time to first token

For a streamed call, send how long the first token took as an attribute of its
`llm` span ([decision 0054](../decisions/0054-time-to-first-token.md)):

| Attribute | Value |
|---|---|
| `pulse.time_to_first_token_ms` | Milliseconds from the start of the call to its first token |

`gen_ai.response.time_to_first_chunk` and
`gen_ai.client.operation.time_to_first_chunk` (seconds) and
`ai.response.msToFirstChunk` (milliseconds) are read too. A value that is
negative or longer than the call is ignored.

## OpenTelemetry (OTLP)

Apps already instrumented with OpenTelemetry can send to Pulse without the SDK,
over HTTP ([decision 0030](../decisions/0030-otlp-ingest.md)) or
[gRPC](#over-grpc) ([decision 0043](../decisions/0043-otlp-over-grpc.md)):

```
POST /v1/traces
Authorization: Bearer pk_<prefix>_<secret>
Content-Type: application/x-protobuf  or  application/json
Content-Encoding: gzip                (optional)
```

Point the OTLP exporter at Pulse with its standard settings:

```bash
OTEL_EXPORTER_OTLP_TRACES_ENDPOINT=http://localhost:8080/v1/traces
OTEL_EXPORTER_OTLP_TRACES_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer%20pk_..."
```

The header value is percent-encoded, as the OpenTelemetry specification asks,
so the space after `Bearer` is `%20`.

Or, from an OpenTelemetry Collector:

```yaml
exporters:
  otlphttp/pulse:
    traces_endpoint: http://localhost:8080/v1/traces
    headers:
      Authorization: Bearer ${env:PULSE_API_KEY}
```

### Over gRPC

Exporters that speak gRPC by default can keep it. The API serves
`opentelemetry.proto.collector.trace.v1.TraceService/Export` on its own port,
4317 (OTLP's port for gRPC), over HTTP/2 without TLS. The Compose file
publishes it on `localhost:4317` (`PULSE_OTLP_GRPC_PORT` in `.env`).

```bash
OTEL_EXPORTER_OTLP_TRACES_ENDPOINT=http://localhost:4317
OTEL_EXPORTER_OTLP_TRACES_PROTOCOL=grpc
OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer%20pk_..."
```

From an OpenTelemetry Collector:

```yaml
exporters:
  otlp/pulse:
    endpoint: localhost:4317
    tls:
      insecure: true
    headers:
      Authorization: Bearer ${env:PULSE_API_KEY}
```

The key, the rate limits, the 4 MiB and 2,000-span limits and the mapping
below are the same as for `/v1/traces`. Messages may be gzipped
(`grpc-encoding: gzip`).

Beyond one machine, put the port behind a TLS proxy that forwards gRPC over
HTTP/2 (Caddy, nginx `grpc_pass`, Envoy, most cloud load balancers) and give
exporters its `https://` address. The dashboard's address does not carry gRPC.
To run the API image without the Compose file, give it both endpoints:

```bash
ASPNETCORE_HTTP_PORTS=
Kestrel__Endpoints__Http__Url=http://+:8080
Kestrel__Endpoints__OtlpGrpc__Url=http://+:4317
Kestrel__Endpoints__OtlpGrpc__Protocols=Http2
```

| gRPC status | When | Retry? |
|---|---|---|
| `OK` | Accepted; the `ExportTraceServiceResponse` carries `partial_success` when spans were left out | No |
| `INVALID_ARGUMENT` | The message could not be decoded, the call sent more than one, or a compressed message came without `grpc-encoding` | No |
| `RESOURCE_EXHAUSTED` | The message is over 4 MiB | No |
| `RESOURCE_EXHAUSTED` with `RetryInfo` | Rate limited, or too many wrong keys from one address | After the delay |
| `UNIMPLEMENTED` | A `grpc-encoding` other than `gzip` or `identity` | No |
| `UNAVAILABLE` with `RetryInfo` | Pulse is catching up on stored spans | After the delay |
| `UNAUTHENTICATED` | The key is missing, wrong or revoked | No |

A failed call has no message: its status and `grpc-message` arrive in the
headers. A request that is not `application/grpc` gets HTTP `415`, and one over
HTTP/1.1 gets HTTP `426`.

### How spans are read

Spans follow the
[GenAI semantic conventions](https://opentelemetry.io/docs/specs/semconv/gen-ai/),
and the older names many instrumentations still send.

| Pulse field | Read from |
|---|---|
| `kind` | `gen_ai.operation.name`: `chat`, `text_completion`, `generate_content`, `embeddings` → `llm`; `execute_tool` → `tool`; `invoke_agent`, `create_agent` → `agent`. Otherwise `llm` when a provider and model are set, `retrieval` when `db.system` is, else `chain` |
| `provider` | `gen_ai.provider.name`, then `gen_ai.system`, lower-cased; `gcp.gemini`, `gcp.vertex_ai` → `google`, `azure.ai.openai` → `openai`. For `gateway` and `openrouter` it is the part of the model's name before the slash: `openai/gpt-5` → `openai` and `gpt-5` |
| `model` | `gen_ai.response.model`, then `gen_ai.request.model` |
| `inputTokens`, `outputTokens` | On `llm` spans only: `gen_ai.usage.input_tokens` / `output_tokens`, then `prompt_tokens` / `completion_tokens`. An agent's span repeats the sum of its calls, so there they stay attributes |
| `input` | `gen_ai.input.messages` (with `gen_ai.system_instructions`), then `gen_ai.prompt`, `gen_ai.prompt.N.*`, and `gen_ai.{system,user,assistant,tool}.message` events; for tools, `gen_ai.tool.call.arguments` |
| `output` | `gen_ai.output.messages`, then `gen_ai.completion`, `gen_ai.completion.N.*` and `gen_ai.choice` events; for tools, `gen_ai.tool.call.result` |
| `status`, `errorMessage` | Span status `ERROR`; the status message, then the `exception` event's `exception.message`, then `error.type` |
| `attributes` | The span's other attributes and the resource's `service.name`, up to 64; the cache counts under [Prompt caching](#prompt-caching) are priced from here |
| `trace.name` | `gen_ai.agent.name` when the root span is an agent, else the root span's name |
| `trace.userRef`, `trace.sessionRef` | `user.id` (or `enduser.id`), `session.id` (or `gen_ai.conversation.id`), on any span |
| `trace.tags` | `pulse.tags`: a string array, or one comma-separated string |
| `trace.metadata` | The resource's `service.name`, `service.version`, `deployment.environment.name`, `telemetry.sdk.language` |

Spans of the Vercel AI SDK before version 7 use `ai.*` names. Pulse reads those
too: the call, its prompt, answer and tool calls, tokens, cached tokens and time
to first token, `ai.telemetry.functionId` as the trace's name, and `userId` and
`sessionId` from its telemetry metadata. Request headers and embedding vectors
are left out.

JSON sent as a string attribute (as `gen_ai.input.messages` usually is) is
stored as JSON. Instrumentations record message content only when asked to,
and Pulse stores it as sent: Privacy Shield redaction runs in the Python and TypeScript
SDKs, not on this endpoint.

Pulse stores every span in the request, not only model calls, so the trace tree
stays whole. To send only model calls from a large app, filter in a collector.

### Responses over HTTP

| Status | Body | Retry? |
|---|---|---|
| 200 | Empty (`{}` in JSON), or `partial_success` with the number of spans left out and the first reason | No |
| 400 | `google.rpc.Status`: the body could not be decoded | No |
| 401 | Problem document, as for `/v1/spans` | No |
| 413 | `google.rpc.Status`: the body is over 4 MiB | No |
| 415 | `google.rpc.Status`: not protobuf or JSON | No |
| 429 | `google.rpc.Status`, `Retry-After` | Yes |
| 503 | `google.rpc.Status`, `Retry-After` | Yes |

Each span is checked on its own against the rules for `/v1/spans`, so a span
that is too old or has a bad id is left out and the rest are stored. Exporters
log a partial success; they do not retry it.

| Limit | Value |
|---|---|
| Body size | 4 MiB as sent **and** after gzip decompression |
| Spans per request | 2,000; any more are left out and counted |
| Attributes per span, event or resource | 128 read |
| Events per span | 128 read |
| Attribute value nesting | 8 levels |

## User feedback

```
POST /v1/feedback
Authorization: Bearer pk_<prefix>_<secret>
Content-Type: application/json
```

What a person thought of an answer: a thumbs up or down on its trace, with an
optional comment ([decision 0051](../decisions/0051-user-feedback.md)). The
SDKs' `feedback` sends it; apps that send OpenTelemetry can post it themselves,
with the trace id their exporter used.

```bash
curl https://pulse.example.com/v1/feedback \
  -H "Authorization: Bearer $PULSE_API_KEY" \
  -H "Content-Type: application/json" \
  -d '{"traceId": "4bf92f3577b34da6a3ce929d0e0e4736", "rating": "down", "comment": "It answered another question."}'
```

| Field | Type | Required | Rules |
|---|---|---|---|
| `traceId` | string | yes | 32 hex characters, not all zeros |
| `rating` | string | yes | `up`, `down`, or `none` to take the trace's feedback back |
| `comment` | string | no | Cut to 2,000 characters; control characters other than line breaks and tabs become spaces. Not with `none` |

- **`204 No Content`** means it is stored.
- **A trace has one feedback.** Sending another replaces it, rating and comment,
  so a retry is safe and a person can change their mind.
- **It can arrive before its trace.** Pulse keeps it and shows it once the trace
  is there. For the same reason it does not check that the trace exists: feedback
  with a mistyped id is accepted and never shows.
- **Send it from your server.** The API key can write traces, so it must not be in
  a web page or a mobile app. Give the page the trace's id with the answer, and
  let it send the id and the click to your server.
- Feedback is deleted with its trace, at the end of the project's retention.
- The body may be 64 KiB; gzip, errors and retries work as for spans. Rate limits
  are the same as for ingest, counted separately.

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
| 202, 204 | — | — |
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

The body is larger than 1 MiB (64 KiB for feedback) before or after
decompression. Send smaller batches; the SDKs flush at 100 spans or 2 seconds,
well below the limit.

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
