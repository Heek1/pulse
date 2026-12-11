# Observing Pulse

Pulse reports its own traces and metrics over OpenTelemetry (OTLP). You can
send them to any OpenTelemetry backend, or to a project in Pulse itself. It is
off until you set an endpoint ([decision 0034](decisions/0034-pulse-observing-itself.md)).

## What Pulse sends

**Traces**

- Every API request except the health probes (`/healthz`, `/readyz`), named
  after its route, such as `POST /v1/spans` or
  `GET /v1/projects/{id}/traces`.
- Inside a request: its database commands (SQL text, never parameter values)
  and its outgoing HTTP calls.
- One span per worker round: `pulse.alerts.evaluate`, `pulse.budgets.refresh`
  and `pulse.partitions.maintain`, each with its database commands.
- Ask Pulse's call to Claude, as a GenAI span named `chat <model>`. It carries
  the model, the input and output tokens and the finish reason, so Pulse prices
  it like any other model call. The question is never recorded.

The worker does not trace the storage of ingested spans: those spans would be
stored by the same path and feed themselves. Metrics describe storage instead.

**Metrics**

| Instrument | What it counts |
|---|---|
| `pulse.ingest.spans` | Spans accepted and queued, by `pulse.ingest.protocol` (`pulse`, `otlp`, or `otlp_grpc` for OTLP over gRPC) |
| `pulse.ingest.spans.rejected` | Spans left out of an accepted OTLP request, by `pulse.ingest.protocol` |
| `pulse.worker.spans` | Spans read from the stream, by `pulse.outcome` (`stored`, `duplicate`, `expired`) |
| `pulse.worker.batch.duration` | Seconds to store one batch in PostgreSQL |
| `pulse.worker.dead_letters` | Stream entries the workers could not store, by `pulse.outcome`: `stored` (kept for the project), `over_limit` (only counted: the project has 1,000) or `no_project` (logged and dropped) |
| `http.server.*`, `kestrel.*` | Requests, durations and status codes, connections (ASP.NET Core) |
| `http.client.*` | Outgoing HTTP calls: alert webhooks, Claude |
| `db.client.*` | Npgsql connection pool and commands |
| `dotnet.*` | The .NET runtime: GC, memory, thread pool, exceptions |

**Logs** stay structured JSON on standard output. Each line logged inside a
traced operation carries its `TraceId` and `SpanId`.

## Settings

Pulse reads the standard OpenTelemetry variables, on the API and the worker alike.

| Variable | Effect |
|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Base URL of the OTLP receiver. Setting it turns telemetry on. |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `http/protobuf` or `grpc`; Pulse itself accepts both, gRPC on port 4317. The Compose file defaults to `http/protobuf`. |
| `OTEL_EXPORTER_OTLP_HEADERS` | Headers for every export, such as `Authorization=Bearer pk_...`. Treat it as a secret. |
| `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`, `..._METRICS_ENDPOINT` | Turn on, and point, one signal only. |
| `OTEL_TRACES_EXPORTER`, `OTEL_METRICS_EXPORTER` | `none` turns that signal off. |
| `OTEL_SDK_DISABLED` | `true` turns everything off. |
| `OTEL_SERVICE_NAME` | Replaces `pulse-api` or `pulse-worker`. |
| `OTEL_TRACES_SAMPLER`, `OTEL_TRACES_SAMPLER_ARG` | Sample a share of requests on a busy instance, such as `parentbased_traceidratio` and `0.1`. |

## Send it to an OpenTelemetry backend

Point both services at a collector, Jaeger, Grafana or any OTLP receiver. With
Docker Compose, put this in `.env`:

```
OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4318
```

## Send it to Pulse itself

1. In the dashboard, create a project for Pulse, such as "Pulse itself", and an
   API key for it.
2. Put this in `.env`, then run `docker compose up -d` again:

   ```
   OTEL_EXPORTER_OTLP_ENDPOINT=http://api:8080
   OTEL_EXPORTER_OTLP_HEADERS=Authorization=Bearer pk_...
   OTEL_METRICS_EXPORTER=none
   ```

   Pulse stores traces, not metrics, hence `OTEL_METRICS_EXPORTER=none`. Send
   metrics to another backend with `OTEL_EXPORTER_OTLP_METRICS_ENDPOINT`
   instead if you want them.
3. Open the project's traces. Each dashboard request is a trace with its
   database commands. A question to Ask Pulse shows its Claude call with tokens
   and cost, and the worker's rounds appear every 30 seconds.

Pulse's exporter identifies itself with the user agent `Pulse-Self-Telemetry`,
and Pulse does not trace those requests, so sending its spans does not create
more spans.
