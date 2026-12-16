# Pulse.Llm

.NET SDK for [Pulse](https://github.com/Heek1/pulse): observability for LLM
applications. No dependencies beyond the base class library, .NET 10 and later,
safe to trim and to compile ahead of time.

```csharp
using Pulse.Llm;

PulseSdk.Init(new PulseOptions { ApiKey = "pk_..." }); // or set PULSE_API_KEY

var answer = await PulseSdk.TraceAsync(
    new PulseTraceOptions { Name = "answer_ticket", UserRef = "user-42", Tags = ["support"] },
    async trace =>
    {
        var documents = await PulseSdk.SpanAsync("search", PulseSpanKind.Retrieval, async span =>
        {
            var found = await SearchAsync(ticket);
            span.SetAttribute("documents", found.Count);
            return found;
        });
        return await DraftAsync(ticket, documents);
    });
```

> **Work in progress.** This is the SDK's core: traces, spans and the
> background sender. Recording model calls through `HttpClient`, Privacy Shield
> and Budget Guard come next, and the package is published to NuGet once they
> are in ([decision 0045](../../docs/decisions/0045-dotnet-sdk.md)). Until
> then, reference the project: `dotnet add reference sdk/dotnet/src/Pulse.Llm`.

## Traces and spans

`PulseSdk.TraceAsync(options, run)` runs `run` as a trace, and
`PulseSdk.SpanAsync(name, kind, run)` runs it as one step of the current trace.
Both return what `run` returns. The span ends when the task completes, and an
exception marks the span failed before it reaches your code unchanged.

| `PulseTraceOptions` | For | Default |
|---|---|---|
| `Name` | Shown in the list of requests | `trace` |
| `Kind` | `Chain`, `Llm`, `Tool`, `Retrieval` or `Agent` | `Chain` |
| `UserRef`, `SessionRef` | Your references for the user and the conversation | |
| `Tags`, `Metadata` | Up to 20 labels and small JSON values to filter by | |

A string instead of the options is the name. Inside `run`, the span lets you
add what you know, for example about a model call made with your own HTTP code:

```csharp
await PulseSdk.SpanAsync("summarise", PulseSpanKind.Llm, async span =>
{
    span.SetModel("mistral", "mistral-small-latest"); // provider and model, for pricing
    span.SetInput(messages);
    var reply = await CallMistralAsync(messages);
    span.SetUsage(reply.Usage.PromptTokens, reply.Usage.CompletionTokens);
    span.SetOutput(reply.Choices[0].Message);
    span.SetAttribute("retries", 0);
});
```

`SetInput` and `SetOutput` take text, a `JsonNode`, a `JsonElement`, or any
object, copied through its public properties (or recorded as its text where
reflection is trimmed away).

`PulseSdk.CurrentSpan` is the span of the code that is running. It follows
your code across `await` (`AsyncLocal`), so concurrent requests never mix.
Synchronous code has `PulseSdk.Trace` and `PulseSdk.Span`, and code that
cannot pass a lambda can start a span that ends when it is disposed:

```csharp
using var span = PulseSdk.StartSpan("rerank", PulseSpanKind.Tool);
// ... the span is current until the end of the scope
```

## Guarantees

- **Never breaks your app.** SDK errors are caught and reported as warnings
  (on standard error by default, or pass `Logger`). If Pulse is down, your code
  runs exactly as before. `Init` throws only for options that cannot work,
  such as a sample rate above 1.
- **Never blocks.** Spans are queued and sent every 2 seconds or 100 spans,
  gzip-compressed, with retries that honour `Retry-After`. The queue is
  bounded; when it is full the oldest spans are dropped and counted.
- **Sends what is queued at exit.** When the process ends normally, queued
  spans are sent first, for up to 5 seconds. In serverless functions, call
  `await PulseSdk.FlushAsync()` before you return; before ending the process
  any other way, call `await PulseSdk.ShutdownAsync()`.
- **No-op until configured.** Without `Init` and an API key, spans cost
  almost nothing and send nothing, so it is safe in tests and tools.
- **Every span fits the ingest contract.** Pulse rejects a whole batch when one
  span is invalid, so the SDK cleans each span before it is queued. Names lose
  control characters, and attributes are cut to 64 values within 16 KiB.
  Content is copied when captured, so later changes to your objects do not
  leak in. Content over 32 KiB is replaced by a preview marker, and requests
  are split to stay under 1 MiB.

## Keep the key on the server

A Pulse API key can only send spans to its project, but anyone who holds it can
do that. Keep it in your server's configuration, never in a desktop or mobile
app you ship to users. If a key leaks, revoke it in the project's settings:
Pulse refuses it at once.

## Configuration

| `PulseOptions` | Environment variable | Default |
|---|---|---|
| `ApiKey` | `PULSE_API_KEY` | none: nothing is sent |
| `Endpoint` | `PULSE_ENDPOINT` | `http://localhost:8080` |
| `Enabled` | `PULSE_ENABLED` | `true` |
| `SampleRate` (whole traces) | `PULSE_SAMPLE_RATE` | `1` |
| `CaptureContent` | `PULSE_CAPTURE_CONTENT` | `true` |

Also `FlushInterval`, `MaxBatchSpans`, `MaxQueueSpans`, `MaxRetries`,
`RequestTimeout`, `ShutdownTimeout`, `HttpHandler` (for proxies and tests) and
`Logger`. Options win over environment variables; `PULSE_DEBUG=1` adds debug
messages to the default logger.

## Development

```bash
dotnet test --project sdk/dotnet/tests/Pulse.Llm.Tests
```

MIT licensed.
