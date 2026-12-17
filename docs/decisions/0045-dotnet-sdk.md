# 0045. A .NET SDK that records model calls at the HTTP layer

- **Status:** accepted; its NuGet release is described in
  [0046](0046-publishing-the-dotnet-sdk.md)
- **Date:** 2026-12-16

## Context

.NET applications can already reach Pulse without an SDK: OpenTelemetry .NET,
or `UseOpenTelemetry()` from Microsoft.Extensions.AI, can export GenAI spans to
`/v1/traces` (decisions 0030 and 0043). That gives timings and token counts, but
not what the Python and TypeScript SDKs add in two lines: Privacy Shield before
anything leaves the process, Budget Guard on every model call, captured content
that always fits the ingest contract, and a sender that never gets in the way.

The Python and TypeScript SDKs wrap a client object and recognise it by its
shape (decision 0013). .NET has no transparent proxies over arbitrary objects,
and the provider SDKs (OpenAI, Azure OpenAI, Anthropic, Google Gen AI) expose
sealed, strongly typed clients that differ in every version. What they all
share is that each one accepts an `HttpClient`.

## Decision

- **Same model, same guarantees.** `PulseSdk.Init`, traces, spans, `FlushAsync`
  and `ShutdownAsync` work as in the other SDKs (decision 0032): a no-op until
  configured, never throws into the application, never blocks it, and cleans
  every span to fit the ingest contract (decision 0010) before it is queued.
  The `PULSE_*` environment variables mean the same.
- **Callbacks and `using`.** `TraceAsync(name, async span => …)` and
  `SpanAsync(…)` run code inside a span and end it when the task completes; an
  exception marks the span failed and reaches the caller unchanged.
  `StartTrace(…)` and `StartSpan(…)` return a span to end with `using`, the
  way `Activity` is used. The current span flows across `await` through
  `AsyncLocal`, the counterpart of Python's `contextvars` and Node's
  `AsyncLocalStorage`. Spans are Pulse's own, not `Activity` objects, so an
  application's ASP.NET Core activities never become part of a Pulse trace.
- **Model calls are recorded at the HTTP layer.** `PulseHandler` is a
  `DelegatingHandler` that goes into the `HttpClient` a provider SDK is given.
  It recognises a call by its path: `…/chat/completions`, `…/responses` and
  `…/embeddings` (OpenAI and compatible APIs, Azure OpenAI included),
  `…/v1/messages` (Anthropic), and `…:generateContent` or
  `…:streamGenerateContent` (Gemini API and Vertex AI). It reads the request
  and the response as the provider's JSON, which is the same data the
  TypeScript SDK reads from the SDKs' objects, so the mappings, the output
  shape and the span attributes are the same. Every other request passes
  through untouched. No provider package is referenced, so it works with any
  version of the provider SDKs, and with Microsoft.Extensions.AI clients built
  on them.
- **Streams are recorded as they are read.** A server-sent event stream is
  handed to the application through a stream that changes no byte; the span
  ends at the end of the stream, when it is disposed early (marked
  `pulse.stream.incomplete`), or when reading fails.
- **The provider comes from the host.** `api.openai.com` and Azure OpenAI hosts
  are `openai`, `api.anthropic.com` is `anthropic`, the Gemini and Vertex AI
  hosts are `google`; another host is named by its domain (`api.groq.com` is
  `groq`), or by the `provider` the handler is given.
- **Budget Guard acts on the request.** `downgrade` rewrites the model in the
  request body (or in Gemini's path) before it is sent; `block` throws
  `BudgetExceededException` from the handler, so nothing reaches the provider.
- **Privacy Shield gives the same placeholders.** Same detectors, order, checks
  and key derivation as decision 0014; tests pin placeholders computed by the
  Python SDK.
- **`net10.0`, no dependencies.** .NET 10 is the supported long-term release,
  and .NET 11 applications use the same package. The SDK uses only the base
  class library (`System.Text.Json`, `System.IO.Compression`,
  `System.Security.Cryptography`), and is safe to trim and compile ahead of
  time. Content captured from an arbitrary object is copied through its public
  properties where reflection is available, and recorded as the object's text
  where it is trimmed away.
- **Published as `Pulse.Llm`.** The NuGet id is free, and so is the `Pulse.`
  prefix. The namespace is `Pulse.Llm` and the entry point `PulseSdk`, the way
  Sentry uses `SentrySdk`: a type named `Pulse` would clash with the
  namespace. Releases are tagged `dotnet-sdk/vX.Y.Z` and published from the
  existing workflow with NuGet's trusted publishing, which waits for the
  maintainer's nuget.org account (decision 0033). Nothing is published before
  Privacy Shield, the handler and Budget Guard are in.

## Consequences

- A provider SDK that cannot be given an `HttpClient` is not recorded
  automatically; `SpanAsync` with `SetModel`, `SetUsage` and `SetOutput`
  records such calls by hand.
- Anthropic models on Amazon Bedrock and Vertex AI use other paths and are not
  recognised in the first version.
- The SDK is part of `Pulse.slnx`, so CI formats, builds and tests it with the
  server, while its version and releases are its own.
- There is no `ILogger` or `IHostedService` integration in the first version,
  which keeps it free of dependencies: warnings go to standard error or to a
  logger the application passes, and queued spans are sent when the process
  exits. Apps that end abruptly call `ShutdownAsync` themselves.
