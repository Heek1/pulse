# 0034. Pulse observing itself with OpenTelemetry

- **Status:** accepted
- **Date:** 2026-12-07

## Context

An operator running Pulse needs to see it work: how long ingest takes, how far
the worker is behind, which dashboard query is slow, what Ask Pulse's model
calls cost. Pulse already reads OpenTelemetry (decision 0030), so the natural
way to report its own health is to write it: OTLP to any backend, including a
project in Pulse itself.

Two things make that harder than adding the SDK:

- **Feedback loops.** If Pulse sends its spans to itself, the request that
  carries them is traced, and that span is sent in the next export, for ever.
  The worker is worse: storing spans runs database commands, and spans for
  those commands would be stored by the same commands.
- **Noise.** Container health probes hit `/readyz` every few seconds, and
  background loops poll the database without anything around them.

## Decision

- **Off unless an endpoint is set.** `AddPulseTelemetry` (Pulse.Hosting) reads
  the standard variables: `OTEL_EXPORTER_OTLP_ENDPOINT` or a per-signal
  endpoint turns it on; `OTEL_SDK_DISABLED=true`, `OTEL_TRACES_EXPORTER=none`
  and `OTEL_METRICS_EXPORTER=none` turn it, or a signal, off.
  `OTEL_SERVICE_NAME` overrides `pulse-api` and `pulse-worker`. Every other
  `OTEL_*` setting (protocol, headers, sampler) is the OpenTelemetry SDK's own.
- **Traces:** incoming requests (ASP.NET Core), database commands (Npgsql),
  outgoing HTTP calls, one span per worker round (alert evaluation, Budget
  Guard, partition maintenance), and Ask Pulse's Claude call as a GenAI client
  span with the model, the token counts and the finish reason, so a Pulse that
  observes itself prices its own model calls. Never the question.
- **Metrics:** ASP.NET Core, Kestrel, HttpClient, the .NET runtime and Npgsql,
  plus the `Pulse` meter: `pulse.ingest.spans` (by protocol),
  `pulse.ingest.spans.rejected`, `pulse.worker.spans` (stored, duplicate or
  expired), `pulse.worker.batch.duration` and `pulse.worker.dead_letters`.
- **Logs stay on standard output** as JSON, with the trace and span ids from the
  current activity, so the existing log pipeline is unchanged.
- **No loops, no noise:**
  - Pulse's exporter sends with the user agent `Pulse-Self-Telemetry`, and
    requests carrying it are not traced. The health endpoints are not traced
    either.
  - A sampler wraps the SDK's own and drops client spans that would start a
    trace. A database command or HTTP call is traced only inside an operation:
    a request or a worker round.
  - The worker stores spans without a span around it. Storage is described by
    metrics only.

## Consequences

- Sending Pulse's telemetry to Pulse itself is a project and a key away
  ([docs/OBSERVING-PULSE.md](../OBSERVING-PULSE.md)). Pulse accepts traces only, so metrics
  then need `OTEL_METRICS_EXPORTER=none` or a second endpoint.
- Anyone can send the self-telemetry user agent to keep a request's span out of
  Pulse's own traces. That hides only the span: the request is still
  authenticated, rate-limited and counted in the metrics.
- Spans hold routes, SQL text without parameter values, durations and the Ask
  Pulse model's name and token counts. They never hold trace content,
  questions or keys. `OTEL_EXPORTER_OTLP_HEADERS` holds an API key when the
  backend needs one, so it is a secret like any other.
- The OpenTelemetry .NET SDK, its OTLP exporter, its hosting extension and the
  ASP.NET Core instrumentation (Apache-2.0, 1.21.0) join the runtime
  dependencies.
