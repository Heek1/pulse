# 0043. OTLP over gRPC

- **Status:** accepted
- **Date:** 2026-12-12

## Context

Decision 0030 accepted OTLP over HTTP only, on the grounds that every exporter
can speak it. That is true, but several exporters speak gRPC unless told
otherwise:

- the .NET exporter;
- Python's auto-instrumentation (`OTEL_TRACES_EXPORTER=otlp`);
- the Collector's plain `otlp` exporter.

An app that already sends to a gRPC endpoint then needs a protocol change, and
sometimes a new package, before it can send to Pulse. OTLP's default port for
gRPC is 4317.

## Decision

- **`TraceService/Export` on its own port, 4317.**
  - The API listens for HTTP/2 without TLS (prior knowledge, "h2c") on a
    second Kestrel endpoint, set by configuration:
    `Kestrel__Endpoints__OtlpGrpc__Url=http://+:4317` and
    `Kestrel__Endpoints__OtlpGrpc__Protocols=Http2`. Compose sets both.
  - HTTP/1.1 stays on 8080.
  - The port is separate because gRPC needs HTTP/2 end to end, while the
    dashboard's proxy and many hosting front ends forward HTTP/1.1.
  - Because 4317 is OTLP's default port, an exporter needs only the host.
  - TLS ends at the operator's proxy, as it does for the HTTP API. That proxy
    must forward gRPC (Caddy, nginx `grpc_pass`, Envoy, most cloud load
    balancers).
- **No gRPC library.**
  - A unary gRPC call is an HTTP/2 POST to
    `/opentelemetry.proto.collector.trace.v1.TraceService/Export`. The request
    carries one length-prefixed protobuf message, and the response carries one
    message and a status in trailers.
  - Pulse writes that framing itself (`GrpcWire`). It reuses decision 0030's
    protobuf reader and response encoder.
  - `Grpc.AspNetCore` would bring a protobuf runtime, code generated from the
    `.proto` files, and a second request pipeline, all for one method.
- **Same key, limits, queue and mapping.**
  - The project key arrives as `authorization: Bearer` metadata
    (`OTEL_EXPORTER_OTLP_HEADERS`, or the Collector's `headers`).
  - The rate limits are the same as for `/v1/spans` and `/v1/traces`.
  - The message limit is 4 MiB before and after decompression, and a request
    carries at most 2,000 spans.
  - Spans go to the same stream, mapped by `GenAiSpans` and answered with the
    same partial success.
- **Compression.** `grpc-encoding: gzip` or `identity`. Any other encoding is
  answered with `UNIMPLEMENTED` and `grpc-accept-encoding: gzip,identity`.
  Responses are not compressed.
- **Statuses.** A failure is a trailers-only response, as gRPC specifies:
  `grpc-status`, `grpc-message` (percent-encoded) and, where a retry helps,
  `grpc-status-details-bin`. That last header is a `google.rpc.Status` with a
  `google.rpc.RetryInfo`, whose delay OTLP exporters honour.

  | Case | Status |
  |---|---|
  | Accepted (some spans may be left out) | `OK`, with an `ExportTraceServiceResponse` |
  | Undecodable message, more than one message, or a compressed message without an encoding | `INVALID_ARGUMENT` |
  | Message larger than 4 MiB | `RESOURCE_EXHAUSTED`, no `RetryInfo` (not retried) |
  | Rate limited | `RESOURCE_EXHAUSTED` with `RetryInfo` |
  | Missing or wrong key | `UNAUTHENTICATED` |
  | Too many failed keys from one address | `RESOURCE_EXHAUSTED` with `RetryInfo` |
  | Queue full | `UNAVAILABLE` with `RetryInfo` |

  A request whose content type is not `application/grpc` (or
  `application/grpc+proto`) gets HTTP `415`, as the gRPC protocol asks. A
  request that cannot carry trailers gets HTTP `426`.

## Consequences

- An app or Collector that exports over gRPC sends to Pulse by setting the
  endpoint to `http://<pulse-host>:4317` and the `Authorization` header.
- Operators expose a second port, and a TLS proxy in front of it must forward
  gRPC over HTTP/2. The dashboard's origin does not carry gRPC.
- The framing is a small piece of code to keep correct. Integration tests check
  it with the OpenTelemetry .NET SDK's own gRPC exporter over a real Kestrel
  server, and check each status against a hand-built request.
- Decision 0030's "gRPC is not accepted" no longer holds; everything else in it
  does.
