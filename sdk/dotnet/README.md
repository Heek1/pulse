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

> **Before the first release.** Version 0.1.0 is ready: traces, spans, the
> background sender, Privacy Shield, recording model calls through
> `HttpClient` and Budget Guard. It goes to NuGet once the maintainer's
> nuget.org account is set up
> ([decision 0046](https://github.com/Heek1/pulse/blob/main/docs/decisions/0046-publishing-the-dotnet-sdk.md)).
> Until then, reference the project: `dotnet add reference sdk/dotnet/src/Pulse.Llm`.

## Model calls

`PulseHandler` records every model call an `HttpClient` makes. Give the
provider SDK a client that sends through it:

```csharp
using var http = new HttpClient(new PulseHandler());

// Anthropic
var claude = new AnthropicClient { ApiKey = anthropicKey, HttpClient = http };

// OpenAI, and anything built on its client (Microsoft.Extensions.AI included)
var chat = new ChatClient("gpt-5-mini", new ApiKeyCredential(openAiKey),
    new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) });
```

With `IHttpClientFactory`, add it to the named client the SDK uses:
`services.AddHttpClient("llm").AddHttpMessageHandler(() => new PulseHandler())`.

Each call becomes an `llm` span inside the current trace, with the provider,
the model, token counts (prompt-cache reads and writes, and reasoning tokens,
included), the prompt and the answer. Answers have the same shape as in the
Python and TypeScript SDKs, so the dashboard and Replay compare them across
providers:

```json
{ "role": "assistant", "content": "...", "tool_calls": [{ "id": "...", "name": "...", "arguments": {} }] }
```

| Requests to | Recorded as |
|---|---|
| `…/chat/completions`, `…/responses` | `chat`: OpenAI, Azure OpenAI and compatible APIs |
| `…/embeddings` | `embeddings` |
| `…/v1/messages` | `chat`: Anthropic |
| `…:generateContent`, `…:streamGenerateContent` | `generate_content`: Gemini API and Vertex AI |

Every other request passes through untouched. Responses reach your code
exactly as the provider sent them. A streamed response is recorded as you read
it, with the time to its first bytes; the span ends at the end of the stream,
when reading fails, or when you dispose it (marked `pulse.stream.incomplete`
if the provider had not finished). The provider comes from the host
(`api.openai.com`, `api.anthropic.com`, the Gemini and Vertex AI hosts), or
from its domain for others (`api.groq.com` is `groq`); set it for a host that
does not say: `new PulseHandler { Provider = "mistral" }`.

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

## Prompt versions

Wrap the calls that use a prompt template in `PulseSdk.Prompt`, and the
dashboard's Prompts page sets its versions side by side: calls, errors, cost
and tokens per call, latency, and each evaluator's pass rate.

```csharp
using (PulseSdk.Prompt("answer_ticket", "4"))
{
    using var response = await http.PostAsJsonAsync("https://api.openai.com/v1/chat/completions", request);
}
```

- The model calls made until the block is disposed (`Llm` spans, including
  those `PulseHandler` records), across `await`, get the OpenTelemetry
  attributes `gen_ai.prompt.name` and `gen_ai.prompt.version`; the spans
  around them do not. The innermost block wins, and concurrent requests keep
  their own (`AsyncLocal`).
- The name is 1 to 128 characters; the version is up to 64 characters or a
  whole number (`PulseSdk.Prompt("answer_ticket", 4)`), sent as its digits,
  and may be left out. A label outside those limits is dropped with a warning;
  the call never throws because of it.
- Both are labels from your code and are stored as sent: keep users' data out
  of them. A version names a template, not a request, so don't use a hash of
  the filled-in prompt. Design notes:
  [decision 0048](../../docs/decisions/0048-prompt-versions.md).

## User feedback

Tell Pulse what your users thought of an answer, and the dashboard shows it on
the trace and in its session, and compares the versions of a prompt by it. Hand
out the trace's id with the answer, and send it back with the click:

```csharp
app.MapPost("/chat", (Question question) =>
    PulseSdk.TraceAsync("support_chat", async _ =>
        new Reply(await AskAsync(question.Message), PulseSdk.CurrentTraceId)));

app.MapPost("/chat/feedback", (Click click) => // called by the thumbs under the answer
{
    PulseSdk.Feedback(click.TraceId, click.Helpful ? FeedbackRating.Up : FeedbackRating.Down, click.Comment);
    return Results.NoContent();
});
```

- A trace has one feedback: sending another replaces it, and
  `FeedbackRating.None` takes it back, as when somebody presses a pressed
  button. Feedback may arrive before its trace does.
- `PulseSdk.CurrentTraceId` is `null` outside a trace and in one that is not
  recorded (sampled out, or Pulse is off), and feedback for `null` does nothing.
- A comment is masked by Privacy Shield, cut to 2,000 characters, and left out
  when content capture is off. The rating is sent either way.
- Feedback goes out in the background with the same retries as spans. A value
  Pulse cannot use, such as a trace id somebody made up, is a warning in the
  log; the call never throws.
- The clicks come from your users, so give your own endpoint the login check
  and the rate limit the rest of your app has. Design notes:
  [decision 0051](../../docs/decisions/0051-user-feedback.md).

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

## Privacy Shield

On by default, and the same as in the Python and TypeScript SDKs: the same
detectors, and the same placeholder for the same value under the same key.
Before anything leaves your process, these are masked:

- captured content (prompts and outputs);
- error messages and text attributes;
- user and session references, tags and trace metadata.

```text
"Refund jane@example.com, card 4111 1111 1111 1111"
→ "Refund <email:hcnhbkijpj>, card <card:aakodmboic>"
```

| `PrivacyDetector` | Finds |
|---|---|
| `Secret` | API keys (OpenAI, Anthropic, Stripe, AWS, GitHub, GitLab, Slack, Google, Pulse) and PEM private keys |
| `Jwt` | JSON Web Tokens |
| `Email` | E-mail addresses |
| `Iban` | IBANs with a valid ISO 13616 checksum |
| `Card` | Card numbers that pass the Luhn check |
| `Phone` | International numbers (`+…` or `00…`) and North American formats |

- **Same value, same placeholder.** Placeholders are an HMAC of the value, so
  you can still see that two calls concern the same customer, but nobody who
  only sees the traces can recover the value. The key is derived from your API
  key. To keep placeholders stable when you rotate keys, set
  `PULSE_PRIVACY_KEY` (or `PrivacyKey`).
- **Only the recorded copy is masked.** Your provider still receives the real
  request.
- Each span counts what was masked (`pulse.privacy.email: 2`, …), so the
  dashboard can show what was blocked, by type, without seeing the values.
- Patterns cannot find everything (names and street addresses, for example). Add
  your own patterns, a `Redact` function, or turn content capture off:

```csharp
PulseSdk.Init(new PulseOptions
{
    PrivacyShield = new PrivacyShieldOptions
    {
        Detect = [PrivacyDetector.Secret, PrivacyDetector.Jwt, PrivacyDetector.Email, PrivacyDetector.Card], // default: all
        Patterns = new Dictionary<string, Regex> { ["order"] = new(@"ORD-\d{6}") }, // → <order:…>
        Redact = text => text.Replace("Acme Corp", "<client>"), // runs last; if it throws, the text is dropped
    },
});
```

A string a pattern cannot finish checking (a custom `Regex` that times out, say)
is dropped too, never sent unmasked.

## Budget Guard

Set a monthly or daily budget for the project in the dashboard and choose what
happens once it is used up. The SDK applies that policy to every model call made
through `PulseHandler`, sampled or not:

| Policy | What the call does | On the span |
|---|---|---|
| `warn` | Runs as asked; a warning is logged (at most once a minute) | `pulse.guard.action = "warn"` |
| `downgrade` | Goes to the cheaper model paired with it in the dashboard, such as `gpt-4.1` → `gpt-4.1-mini`: the handler changes the request's `model`, or the model in Gemini's path, before sending it. A model without a pair is only warned about | `"downgrade"`, and `pulse.guard.requested_model` |
| `block` | Throws `BudgetExceededException` instead of calling the provider | `"block"`, recorded as a failed span |

```csharp
try
{
    reply = await chat.CompleteChatAsync(messages);
}
catch (BudgetExceededException error)
{
    // error.Period is "day" or "month"; error.SpentUsd and error.LimitUsd say by how much
    reply = CachedAnswerOrApology(error);
}
```

- **It never waits for Pulse.** The budget's state is fetched in the background
  at start-up and every 30 seconds after, and each call reads the last answer.
  Its timer never keeps your process alive, and a request for the state gives
  up after 5 seconds.
- **It fails open.** Until the first answer, and whenever Pulse cannot be
  reached for more than three refreshes, calls run as asked. Set
  `GuardOnError = GuardFailureMode.Closed` to treat an unreachable Pulse as a
  used-up budget instead: the last policy seen applies, or `block` if none was.
- **It is a brake, not a quota.** Spend is evaluated every 30 seconds and the
  SDK refreshes every 30 seconds, so a burst can overshoot a limit by up to
  about a minute of calls.
- `BudgetExceededException` is not an `HttpRequestException` or an
  `IOException`, so retry policies that retry network errors do not retry it.
- Dated model ids (`gpt-4.1-2025-04-14`, `claude-sonnet-4-5-20250929`) match
  their pair. Every span the guard touched carries `pulse.guard.action`,
  `pulse.guard.reason` (`exceeded`, or `unreachable` with `GuardOnError`
  `Closed`) and `pulse.guard.period`, and the dashboard marks it in the
  request's waterfall.
- The state is fetched through `HttpHandler` when you set one (for a proxy, say).

## Keep the key on the server

A Pulse API key can only send spans and user feedback to its project and read
that project's Budget Guard state, but anyone who holds it can do so. Keep it
in your server's configuration, never in a desktop or mobile app you ship to
users. If a key leaks, revoke it in the project's settings: Pulse refuses it at
once.

## Configuration

| `PulseOptions` | Environment variable | Default |
|---|---|---|
| `ApiKey` | `PULSE_API_KEY` | none: nothing is sent |
| `Endpoint` | `PULSE_ENDPOINT` | `http://localhost:8080` |
| `Enabled` | `PULSE_ENABLED` | `true` |
| `SampleRate` (whole traces) | `PULSE_SAMPLE_RATE` | `1` |
| `CaptureContent` | `PULSE_CAPTURE_CONTENT` | `true` |
| `Privacy` | `PULSE_PRIVACY` | `true` |
| `PrivacyKey` | `PULSE_PRIVACY_KEY` | derived from the API key |
| `Guard` | `PULSE_GUARD` | `true`: fetch the budget's state and apply its policy |
| `GuardOnError` | `PULSE_GUARD_ON_ERROR` | `Open` (`open`): calls run as asked when Pulse cannot be reached; `Closed` (`closed`) applies the policy instead |

Also `PrivacyShield` (above), `FlushInterval`, `MaxBatchSpans`, `MaxQueueSpans`, `MaxRetries`,
`RequestTimeout`, `ShutdownTimeout`, `HttpHandler` (for proxies and tests) and
`Logger`. Options win over environment variables; `PULSE_DEBUG=1` adds debug
messages to the default logger.

## Development

```bash
dotnet test --project sdk/dotnet/tests/Pulse.Llm.Tests
```

MIT licensed.
