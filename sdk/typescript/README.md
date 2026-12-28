# pulse-llm

TypeScript SDK for [Pulse](https://github.com/Heek1/pulse): observability for
LLM applications. Zero runtime dependencies, Node.js 22.12+, ESM (and `require` works too).

```ts
import * as pulse from "pulse-llm";
import OpenAI from "openai";

pulse.init({ apiKey: "pk_..." }); // or set PULSE_API_KEY
const openai = pulse.wrap(new OpenAI()); // every model call becomes a span

export function answer(ticket: string) {
  return pulse.trace({ name: "answer_ticket", userRef: "user-42", tags: ["support"] }, async () => {
    await pulse.span({ name: "search", kind: "retrieval" }, async (span) => {
      span.setAttribute("documents", 5);
    });
    const reply = await openai.chat.completions.create({
      model: "gpt-5-mini",
      messages: [{ role: "user", content: ticket }],
    });
    return reply.choices[0]?.message.content;
  });
}
```

Install it from npm:

```bash
npm install pulse-llm
```

## Traces and spans

`pulse.trace(options, fn)` runs `fn` as a trace, and `pulse.span(options, fn)`
runs it as one step of the current trace. Both return what `fn` returns. When
`fn` returns a promise, the span ends when the promise settles, and an error
marks the span failed before it reaches your code unchanged.

| Option | For | Default |
|---|---|---|
| `name` | Shown in the waterfall | the function's name |
| `kind` | `chain`, `llm`, `tool`, `retrieval` or `agent` | `chain` |
| `userRef`, `sessionRef` | Your references for the user and the conversation (trace only) | |
| `tags`, `metadata` | Up to 20 labels and small JSON values to filter by (trace only) | |

A string instead of the options object is the name. Inside `fn`, the span lets
you add what you know, for example about a model call Pulse does not wrap:

```ts
await pulse.span({ name: "summarise", kind: "llm" }, async (span) => {
  span.setModel("mistral", "mistral-small-latest"); // provider and model, for pricing
  span.setInput(messages);
  const reply = await callMistral(messages); // your own HTTP call
  span.setUsage(reply.usage.prompt_tokens, reply.usage.completion_tokens);
  span.setOutput(reply.choices[0].message);
  span.setAttribute("retries", 0);
});
```

`pulse.currentSpan()` returns the span of the code that is running. The
current span follows your code across `await`, timers and callbacks
(`AsyncLocalStorage`), so concurrent requests never mix.

## Model clients

`pulse.wrap(client)` returns an object that behaves exactly like `client` and
records each model call as an `llm` span: provider, model, token counts, latency,
finish reason, and (with content capture on) the prompt and the answer.

| Client | Recorded methods |
|---|---|
| `OpenAI`, `AzureOpenAI` ([openai](https://www.npmjs.com/package/openai)) | `chat.completions.create`, `responses.create`, `embeddings.create` |
| `Anthropic`, `AnthropicBedrock`, `AnthropicVertex` ([@anthropic-ai/sdk](https://www.npmjs.com/package/@anthropic-ai/sdk)) | `messages.create` |
| `GoogleGenAI` ([@google/genai](https://www.npmjs.com/package/@google/genai)), for the Gemini API and Vertex AI (since 0.3.0) | `models.generateContent`, `models.generateContentStream` |
| OpenAI-compatible clients (Groq, …) | as OpenAI; pass `{ provider: "groq" }` to name the provider |

- **The SDK's promise stays intact.** `await` gives the provider's result
  unchanged, and its own methods, such as `.withResponse()`, still work.
- **Streams** (`stream: true`) hand every chunk through unchanged. The span ends
  when the stream is read to the end, when you leave the loop early (marked
  `pulse.stream.incomplete`), or when it fails. It also records the time to
  the first token. OpenAI streams report token counts only when you pass
  `stream_options: { include_usage: true }`. Only iterating the stream is
  recorded; `tee()` and `toReadableStream()` reach the original stream.
  Gemini's `generateContentStream` is always recorded as a stream.
- **Gemini:** thinking tokens count as output tokens (and are recorded as
  `pulse.usage.reasoning_tokens`), and thought summaries are left out of the
  answer. The span keeps the model id you asked for, which Pulse prices; the
  version that served it is `gen_ai.response.model`. Chats from `ai.chats`
  call the client's own models, so record them with `pulse.span` for now.
- **Outputs** use one shape for every provider, the same as the Python SDK's:
  `{ role: "assistant", content: "...", tool_calls: [{ id, name, arguments }] }`.
- **Never in the way:** provider errors reach your code unchanged (and mark
  the span failed); if Pulse cannot read a response, the call still returns it.
  A client Pulse does not recognise is returned as is. `wrap` works before
  `init`, and costs nothing while Pulse is not configured.
- **Prompt caching:** input read from or written to the provider's prompt
  cache is recorded as attributes, each a part of the span's input tokens:
  `gen_ai.usage.cache_read.input_tokens`, `gen_ai.usage.cache_creation.input_tokens`,
  and `pulse.usage.cache_creation.long_input_tokens` for Anthropic's 1-hour and
  OpenAI's 12-hour writes. Anthropic's input count includes the cached tokens
  (since 0.2.1), as OpenAI's does, so Pulse prices them at the cache rates
  ([decision 0042](../../docs/decisions/0042-prompt-cache-pricing.md)).
  Reasoning tokens are recorded as `pulse.usage.reasoning_tokens`.

Design notes: [decision 0032](../../docs/decisions/0032-typescript-sdk.md).

## Vercel AI SDK

With the [AI SDK](https://ai-sdk.dev) 7 or later, two lines record every
`generateText`, `streamText`, object and embedding call in the process (since
0.6.0):

```ts
import { registerTelemetry } from "ai";
import * as pulse from "pulse-llm";
import { pulseTelemetry } from "pulse-llm/ai-sdk";

pulse.init({ apiKey: "pk_..." });
registerTelemetry(pulseTelemetry());

await generateText({ model, prompt, tools, telemetry: { functionId: "answer_ticket" } });
```

A call becomes an `agent` span named by its `functionId`, with its model calls
and tools under it. To record some calls only, pass the integration to them
instead: `telemetry: { integrations: pulseTelemetry() }`.

- **The rest of the SDK works as usual.** Prompts and answers go through Privacy
  Shield, a call inside `pulse.trace` joins that trace, `pulse.prompt` marks the
  model calls inside it, and what a tool does is nested under the tool.
- **`recordInputs: false` and `recordOutputs: false`** keep the content of a call
  out of Pulse. Request headers and embedding vectors are never recorded.
- **User and session** come from the call's runtime context, when you include
  them: `runtimeContext: { userId, chatId }` with
  `telemetry: { includeRuntimeContext: { userId: true, chatId: true } }`.
  `sessionId`, `conversationId` and `threadId` work like `chatId`.
- **Stopped streams** (`abortSignal`) are marked `pulse.stream.incomplete`. The
  AI SDK reports no end for a stream nobody reads to its end, so its `agent`
  span is missing; pass an `abortSignal` or call `result.consumeStream()`.

In Next.js, put it in `instrumentation.ts`:

```ts
export async function register() {
  if (process.env.NEXT_RUNTIME === "nodejs") {
    const { registerTelemetry } = await import("ai");
    const pulse = await import("pulse-llm");
    const { pulseTelemetry } = await import("pulse-llm/ai-sdk");
    pulse.init(); // reads PULSE_API_KEY
    registerTelemetry(pulseTelemetry());
  }
}
```

Where the process stops after a request, as on serverless platforms, send the
spans before it does: `after(() => pulse.flush())` with `after` from
`next/server`.

Versions 4 to 6 of the AI SDK report through OpenTelemetry only:
[send those spans to Pulse](../../docs/api/ingest.md#opentelemetry-otlp). They are not masked
on the way.

## LangChain and LangGraph

Pass the handler in `callbacks` (since 0.6.0):

```ts
import { langchainHandler } from "pulse-llm/langchain";

pulse.init({ apiKey: "pk_..." });
await graph.invoke(input, { callbacks: [langchainHandler()], runName: "answer_ticket" });
```

`chain.withConfig({ callbacks: [langchainHandler()] })` does it once for every
call. A run becomes a trace with its model calls, tools, retrievers, graph nodes
and named chains; a graph is an `agent`. Prompt templates, output parsers and
unnamed sequences are left out.

- **The rest of the SDK works as usual**, as with the AI SDK. A `pulse.span` or
  a wrapped client used in a tool or a node is nested under it.
- **The run's config describes the trace:** `runName` is its name, `tags` its
  tags, and in `metadata` the keys `sessionId` (or `conversationId`, `threadId`)
  and `userId` its session and user.
- A graph that waits for a person (`interrupt`) is not a failure; its node
  carries `langgraph.interrupted`.

`pulse-llm` installs neither framework. The handler works with `@langchain/core`
0.3 and 1.x.

**Budget Guard does not stop the calls of either framework.** A listener cannot
change a call before it is made. What they cost still counts towards the budget
and its alerts. Design notes:
[decision 0056](../../docs/decisions/0056-frameworks.md).

## Prompt versions

Run the calls that use a prompt template inside `pulse.prompt`, and the
dashboard's Prompts page sets its versions side by side: calls, errors, cost
and tokens per call, latency, and each evaluator's pass rate.

```ts
const reply = await pulse.prompt({ name: "answer_ticket", version: "4" }, () =>
  openai.chat.completions.create({ model: "gpt-5", messages }),
);
```

- The model calls inside the function (`llm` spans), across `await`, get the
  OpenTelemetry attributes `gen_ai.prompt.name` and `gen_ai.prompt.version`;
  the spans around them do not. The innermost block wins. `pulse.prompt`
  returns what the function returns, promise or not.
- The name is 1 to 128 characters; the version is up to 64 characters or a
  whole number, sent as its digits, and may be left out
  (`pulse.prompt("answer_ticket", fn)`). A label outside those limits is
  dropped with a warning; the call never throws because of it.
- Both are labels from your code and are stored as sent: keep users' data out
  of them. A version names a template, not a request, so don't use a hash of
  the filled-in prompt. Design notes:
  [decision 0048](../../docs/decisions/0048-prompt-versions.md).

## User feedback

Tell Pulse what your users thought of an answer, and the dashboard shows it on
the trace and in its session, and compares the versions of a prompt by it. Hand
out the trace's id with the answer, and send it back with the click:

```ts
app.post("/chat", async (req, res) => {
  const reply = await pulse.trace("support_chat", async () => ({
    answer: await ask(req.body.message),
    traceId: pulse.currentTraceId(),
  }));
  res.json(reply);
});

app.post("/chat/feedback", (req, res) => { // called by the thumbs under the answer
  pulse.feedback(req.body.traceId, req.body.helpful ? "up" : "down", { comment: req.body.comment });
  res.sendStatus(204);
});
```

- A trace has one feedback: sending another replaces it, and `"none"` takes it
  back, as when somebody presses a pressed button. Feedback may arrive before
  its trace does.
- `pulse.currentTraceId()` is `undefined` outside a trace and in one that is not
  recorded (sampled out, or Pulse is off), and feedback for `undefined` does
  nothing.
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
  (`console.warn` by default, or pass `logger`). If Pulse is down, your code
  runs exactly as before. `init` throws only for options that cannot work,
  such as a sample rate above 1.
- **Never blocks.** Spans are queued and sent every 2 seconds or 100 spans,
  gzip-compressed, with retries that honour `Retry-After`. The queue is
  bounded; when it is full the oldest spans are dropped and counted. The SDK's
  timers never keep your process alive.
- **Sends what is queued at exit.** When the event loop runs dry, queued spans
  are sent before the process ends. `process.exit()` and signals skip that, so
  call `await pulse.shutdown()` first. In serverless functions, call
  `await pulse.flush()` before you return.
- **No-op until configured.** Without `init()` and an API key, spans cost
  almost nothing and send nothing, so it is safe in tests and scripts.
- **Every span fits the ingest contract.** Pulse rejects a whole batch when one
  span is invalid, so the SDK cleans each span before it is queued. Names lose
  control characters, and attributes are cut to 64 values within 16 KiB.
  Content is copied when captured, so later changes to your objects do not
  leak in. Content over 32 KiB is replaced by a preview marker, and requests
  are split to stay under 1 MiB.

## Privacy Shield

On by default, and the same as in the Python SDK: the same detectors, and the
same placeholder for the same value under the same key. Before anything leaves
your process, these are masked:

- captured content (prompts and outputs);
- error messages and text attributes;
- user and session references, tags and trace metadata.

```text
"Refund jane@example.com, card 4111 1111 1111 1111"
→ "Refund <email:hcnhbkijpj>, card <card:aakodmboic>"
```

| Detector | Finds |
|---|---|
| `secret` | API keys (OpenAI, Anthropic, Stripe, AWS, GitHub, GitLab, Slack, Google, Pulse) and PEM private keys |
| `jwt` | JSON Web Tokens |
| `email` | E-mail addresses |
| `iban` | IBANs with a valid ISO 13616 checksum |
| `card` | Card numbers that pass the Luhn check |
| `phone` | International numbers (`+…` or `00…`) and North American formats |

- **Same value, same placeholder.** Placeholders are an HMAC of the value, so
  you can still see that two calls concern the same customer, but nobody who
  only sees the traces can recover the value. The key is derived from your API
  key. To keep placeholders stable when you rotate keys, set
  `PULSE_PRIVACY_KEY` (or `privacy: { key }`).
- **Only the recorded copy is masked.** Your provider still receives the real
  request.
- Each span counts what was masked (`pulse.privacy.email: 2`, …), so the
  dashboard can show what was blocked, by type, without seeing the values.
- Patterns cannot find everything (names and street addresses, for example). Add
  your own patterns, a `redact` function, or turn content capture off:

```ts
pulse.init({
  privacy: {
    detect: ["secret", "jwt", "email", "card"], // default: all
    patterns: { order: /ORD-\d{6}/ }, // → <order:…>
    redact: (text) => text.replaceAll("Acme Corp", "<client>"), // runs last; if it throws, the text is dropped
  },
});
```

## Budget Guard

Since 0.3.0. Set a monthly or daily budget for the project in the dashboard and choose what
happens once it is used up. The SDK applies that policy to every call made
through a wrapped client:

| Policy | What the call does | On the span |
|---|---|---|
| `warn` | Runs as asked; a warning is logged (at most once a minute) | `pulse.guard.action = "warn"` |
| `downgrade` | Goes to the cheaper model paired with it in the dashboard, such as `gpt-4.1` → `gpt-4.1-mini`; a model without a pair is only warned about | `"downgrade"`, and `pulse.guard.requested_model` |
| `block` | Rejects with `pulse.BudgetExceeded` instead of calling the provider | `"block"`, recorded as a failed span |

```ts
try {
  reply = await openai.chat.completions.create({ model: "gpt-4.1", messages });
} catch (error) {
  if (!(error instanceof pulse.BudgetExceeded)) throw error;
  // error.period is "day" or "month"; error.spentUsd and error.limitUsd say by how much
  reply = cachedAnswerOrApology(error);
}
```

- **It never waits for Pulse.** The budget's state is fetched in the background
  at start-up and every 30 seconds after, and each call reads the last answer.
  Its timers never keep your process alive. A request in flight can hold up the
  end of the process only while it is still connecting to an address that does
  not answer, for at most 5 seconds.
- **It fails open.** Until the first answer, and whenever Pulse cannot be
  reached for more than three refreshes, calls run as asked. Pass
  `guardOnError: "closed"` to treat an unreachable Pulse as a used-up budget
  instead: the last policy seen applies, or `block` if none was.
- **It is a brake, not a quota.** Spend is evaluated every 30 seconds and the
  SDK refreshes every 30 seconds, so a burst can overshoot a limit by up to
  about a minute of calls.
- Dated model ids (`gpt-4.1-2025-04-14`, `claude-sonnet-4-5-20250929`) match
  their pair. Every span the guard touched carries `pulse.guard.action`,
  `pulse.guard.reason` (`exceeded`, or `unreachable` with
  `guardOnError: "closed"`) and `pulse.guard.period`, and the dashboard marks
  it in the request's waterfall.
- The state is fetched with `node:http`, or with the `fetch` you pass to
  `init` (for a proxy, say).

## Keep the key on the server

A Pulse API key can only send spans and user feedback to its project and read
that project's Budget Guard state, but anyone who holds it can do so. Keep it
in your server's environment, never in a browser bundle or a mobile app. If a
key leaks, revoke it in the project's settings: Pulse refuses it at once.

## Configuration

| Option | Environment variable | Default |
|---|---|---|
| `apiKey` | `PULSE_API_KEY` | none: nothing is sent |
| `endpoint` | `PULSE_ENDPOINT` | `http://localhost:8080` |
| `enabled` | `PULSE_ENABLED` | `true` |
| `sampleRate` (whole traces) | `PULSE_SAMPLE_RATE` | `1` |
| `captureContent` | `PULSE_CAPTURE_CONTENT` | `true` |
| `privacy` | `PULSE_PRIVACY` | `true` |
| `privacyKey` | `PULSE_PRIVACY_KEY` | derived from the API key |
| `guard` | `PULSE_GUARD` | `true`: fetch the budget's state and apply its policy |
| `guardOnError` | `PULSE_GUARD_ON_ERROR` | `"open"`: calls run as asked when Pulse cannot be reached; `"closed"` applies the policy instead |

Also `flushIntervalMs`, `maxBatchSpans`, `maxQueueSpans`, `maxRetries`,
`requestTimeoutMs`, `shutdownTimeoutMs`, `fetch` (for proxies and tests) and
`logger`. Options win over environment variables.

## Not yet

The SDK runs on Node.js, not in browsers or edge runtimes, because it sends with
an API key; [decision 0032](../../docs/decisions/0032-typescript-sdk.md) says why.

## Development

```bash
npm ci
npm run typecheck && npm test && npm run build
```

MIT licensed.
