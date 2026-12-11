# 0030. OTLP/HTTP ingest with the GenAI semantic conventions

- **Status:** accepted; the refusal of gRPC is replaced by [0043](0043-otlp-over-grpc.md)
- **Date:** 2026-12-07

## Context

Many applications are already instrumented with OpenTelemetry, and the GenAI
semantic conventions (`gen_ai.*`) describe model calls: provider, model, token
usage and, when the app opts in, the messages. Asking those apps to add the
Pulse SDK as well would mean two sets of spans for the same calls. Pulse should
accept what their exporter already sends, and still store the same normalised
spans as `/v1/spans`, so cost, the dashboard and alerts work unchanged.

## Decision

- **`POST /v1/traces`, OTLP/HTTP.** The path the OTLP exporter uses by default,
  so pointing `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` (or the collector's
  `otlphttp` exporter) at Pulse is enough. Both encodings are accepted:
  `application/x-protobuf` and `application/json`, optionally gzipped. gRPC is
  not: it needs HTTP/2 end to end and a second set of limits, and every OTLP
  exporter and the collector speak HTTP.
- **Same key, limits and queue.** The project API key goes in the
  `Authorization: Bearer` header (`OTEL_EXPORTER_OTLP_HEADERS`). The request
  goes through the same rate limits as `/v1/spans`, and accepted spans go onto
  the same Redis Stream in envelopes of at most 500 spans, so workers, storage
  and pricing do not know where a span came from.
- **A hand-written protobuf reader, no dependency.** Pulse reads only the
  fields it uses from `ExportTraceServiceRequest` and skips the rest. The
  reader is bounds-checked and refuses groups, wrong wire types and truncated
  fields with `400`. Limits: 4 MiB body before and after decompression, 2,000
  spans per request (any more are rejected and counted), 128 attributes and
  128 events per span, values nested at most 8 deep. A generated client would
  bring a protobuf runtime and code to keep in step with the upstream schema
  for the six messages Pulse reads.
- **The GenAI conventions decide the span.** `gen_ai.operation.name` picks the
  kind (`chat`, `text_completion`, `generate_content`, `embeddings` are model
  calls; `execute_tool` a tool; `invoke_agent`, `create_agent` an agent); a
  span with a provider and a model is a model call, one with `db.system` a
  retrieval, and anything else a chain step, so the app's own spans keep the
  tree whole. Provider comes from `gen_ai.provider.name` (or the older
  `gen_ai.system`), with the convention's names mapped to Pulse's price list
  (`gcp.vertex_ai` → `google`, `azure.ai.openai` → `openai`); model from
  `gen_ai.response.model`, then `gen_ai.request.model`; tokens from
  `gen_ai.usage.input_tokens` and `output_tokens` (or `prompt_tokens` and
  `completion_tokens`).
- **Content when the app sends it.** Input and output come from
  `gen_ai.input.messages`, `gen_ai.output.messages` and
  `gen_ai.system_instructions`, then the older forms: `gen_ai.prompt` and
  `gen_ai.completion`, indexed attributes (`gen_ai.prompt.0.content`), and
  message events (`gen_ai.user.message`, `gen_ai.choice`). Tool spans keep
  `gen_ai.tool.call.arguments` and `result`. Content is truncated like any
  other (32 KiB).
- **Trace fields.** The root span names the trace. `user.id` (or `enduser.id`),
  `session.id` (or `gen_ai.conversation.id`) and `pulse.tags` may be set on
  any span. The resource's `service.name`, `service.version` and deployment
  environment become the trace's metadata, and `service.name` is added to each
  span's attributes.
- **Partial success.** Each span is mapped and validated on its own. Spans that
  fail are left out and counted in the response's `partial_success` with the
  first reason, as OTLP specifies; the rest are stored. Exporters do not retry a
  partial success, and a bad span would otherwise cost the good ones.
- **OTLP-shaped errors.** Failures answer with a `google.rpc.Status` in the
  request's encoding: `400` for an undecodable body, `413`, `415`, `429` with
  `Retry-After` for rate limits, and `503` with `Retry-After` when the queue is
  full. Exporters retry `429` and `503`. If the queue fills part-way through a
  large request, the whole request is retried; the worker stores a span once,
  so the spans already queued are not counted twice.

## Consequences

- An app instrumented with OpenTelemetry (or a collector in front of many apps)
  sends to Pulse by changing two environment variables.
- Pulse stores every span it receives, not only model calls. A collector's
  filter processor can keep only `gen_ai.*` spans and their parents when an
  app's traces are large.
- Message content arrives only if the instrumentation records it, which the
  conventions leave off by default. Privacy Shield redaction runs in the Python
  SDK, so content sent over OTLP is stored as sent; the docs say so.
- Mapping lives in one place (`GenAiSpans`); as the conventions move, new
  attribute names are added there with a test.
