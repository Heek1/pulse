# pulse-llm

Python SDK for [Pulse](https://github.com/Heek1/pulse): observability for LLM
applications. Zero runtime dependencies, Python 3.11+. The distribution is
called `pulse-llm`; the module you import is `pulse`.

```python
import pulse
from openai import OpenAI

pulse.init(api_key="pk_...")  # or set PULSE_API_KEY
client = pulse.wrap(OpenAI())  # every model call becomes a span


@pulse.trace(name="answer_ticket", user_ref="user-42", tags=["support"])
def answer(ticket: str) -> str:
    with pulse.span("search", kind="retrieval") as span:
        span.set_attribute("documents", 5)
    response = client.chat.completions.create(model="gpt-4.1-mini", messages=[{"role": "user", "content": ticket}])
    return response.choices[0].message.content
```

Install it from PyPI:

```bash
pip install pulse-llm
```

## Conversations

Give the traces of one chat the same `session_ref`, and the dashboard's
**Sessions** page puts them back together: what was asked and answered, turn by
turn, with the tokens, cost and failures of the whole conversation.

```python
def reply(chat_id: str, user_id: str, message: str) -> str:
    with pulse.trace(name="support_chat", session_ref=chat_id, user_ref=user_id):
        response = client.chat.completions.create(model="gpt-4.1-mini", messages=[{"role": "user", "content": message}])
        return response.choices[0].message.content
```

`session_ref` and `user_ref` are your own ids, up to 256 characters each. Use
ids that mean nothing outside your system, not names or e-mail addresses.

## Model clients

`pulse.wrap(client)` returns an object that behaves exactly like `client` and
records each model call as an `llm` span: provider, model, token counts, latency,
finish reason, and (with content capture on) the prompt and the answer.

| Client | Recorded methods |
|---|---|
| OpenAI, `AsyncOpenAI`, Azure OpenAI | `chat.completions.create`, `responses.create`, `embeddings.create` |
| Anthropic, `AsyncAnthropic` | `messages.create` |
| Google Gen AI (`google.genai.Client`) | `models.generate_content[_stream]`, `aio.models.generate_content[_stream]` |
| OpenAI-compatible SDKs (Groq, …) | as OpenAI; pass `provider="..."` to name the provider |

- **Streams** pass every chunk through unchanged; the span is finished when
  the stream ends, is closed, or is garbage-collected (marked
  `pulse.stream.incomplete` if it was not read to the end), and records the
  time to the first token. OpenAI streams report token counts only when you
  pass `stream_options={"include_usage": True}`. Pulse never adds this for
  you, because some compatible servers reject it.
- **Outputs** use one shape for every provider, so models can be compared:
  `{"role": "assistant", "content": "...", "tool_calls": [{"id", "name", "arguments"}]}`.
- **Never in the way:** provider errors reach your code unchanged (and mark
  the span failed); if Pulse cannot read a response, the call still returns it.
  A client Pulse does not recognise is returned as is. `wrap` works before
  `init`, and costs nothing while Pulse is not configured.
- **Prompt caching:** input read from or written to the provider's prompt
  cache is recorded as attributes, each a part of the span's input tokens:
  `gen_ai.usage.cache_read.input_tokens`, `gen_ai.usage.cache_creation.input_tokens`,
  and `pulse.usage.cache_creation.long_input_tokens` for Anthropic's 1-hour and
  OpenAI's 12-hour writes. Anthropic's input count includes the cached tokens
  (since 0.2.0), as OpenAI's and Google's do, so Pulse prices them at the cache
  rates ([decision 0042](../../docs/decisions/0042-prompt-cache-pricing.md)).
  Reasoning tokens are recorded as `pulse.usage.reasoning_tokens`. Cost is
  computed at list price.

For any other call, a `with pulse.span("...", kind="llm") as span:` block with
`span.set_model(...)` and `span.set_usage(...)` records the same fields. Design notes:
[decision 0013](../../docs/decisions/0013-sdk-client-wrappers.md).

## LangChain and LangGraph

One line records everything LangChain runs in the process (since 0.5.0):

```python
import pulse
import pulse.langchain

pulse.init(api_key="pk_...")
pulse.langchain.instrument()

chain.invoke({"question": "Where is my order?"}, config={"run_name": "answer_ticket"})
```

To record some calls only, pass a handler instead:
`config={"callbacks": [pulse.langchain.PulseCallbackHandler()]}`.

A run becomes a trace with its model calls, tools, retrievers, graph nodes and
named chains; a graph is an `agent`. Prompt templates, output parsers and
unnamed sequences are left out.

- **The rest of the SDK works as usual.** Prompts and answers go through Privacy
  Shield, a run inside `pulse.trace` joins that trace, `pulse.prompt` marks the
  model calls inside it, and a `pulse.span` or a wrapped client used in a tool
  or a node is nested under it.
- **The run's config describes the trace:** `run_name` is its name, `tags` its
  tags, and in `metadata` the keys `session_id` (or `conversation_id`,
  `thread_id`) and `user_id` its session and user.
- **Tokens** are those LangChain reports. `ChatOpenAI` includes them in streams,
  except with a `base_url` of your own: add `stream_usage=True` there.
- **Budget Guard does not stop these calls.** A listener cannot change a call
  before it is made. What they cost still counts towards the budget and its
  alerts.
- A graph that waits for a person (`interrupt`) is not a failure; its node
  carries `langgraph.interrupted`.

`pulse-llm` does not install LangChain. The module works with `langchain-core`
0.3 and 1.x. Design notes:
[decision 0056](../../docs/decisions/0056-frameworks.md).

## Prompt versions

Wrap the calls that use a prompt template in `pulse.prompt`, and the
dashboard's Prompts page sets its versions side by side: calls, errors, cost
and tokens per call, latency, and each evaluator's pass rate.

```python
with pulse.prompt("answer_ticket", version="4"):
    client.chat.completions.create(model="gpt-4.1-mini", messages=messages)


@pulse.prompt("classify_ticket", version="2026-12-18")  # or on a function
async def classify(ticket: str) -> str: ...
```

- The model calls inside the block (`llm` spans) get the OpenTelemetry
  attributes `gen_ai.prompt.name` and `gen_ai.prompt.version`; the spans
  around them do not. The innermost block wins. Blocks follow `await` like
  spans, and work as `with`, `async with` or a decorator.
- The name is 1 to 128 characters; the version is up to 64 characters or a
  whole number, sent as its digits, and may be left out. A label outside
  those limits is dropped with a warning; the block never raises.
- Both are labels from your code and are stored as sent: keep users' data out
  of them. A version names a template, not a request, so don't use a hash of
  the filled-in prompt. Design notes:
  [decision 0048](../../docs/decisions/0048-prompt-versions.md).

## User feedback

Tell Pulse what your users thought of an answer, and the dashboard shows it on
the trace and in its session, and compares the versions of a prompt by it. Hand
out the trace's id with the answer, and send it back with the click:

```python
@app.post("/chat")
def chat(message: str) -> dict[str, str | None]:
    with pulse.trace("support_chat"):
        return {"answer": ask(message), "trace_id": pulse.current_trace_id()}


@app.post("/chat/feedback")  # called by the thumbs under the answer
def rate(helpful: bool, trace_id: str | None = None, comment: str | None = None) -> None:
    pulse.feedback(trace_id, "up" if helpful else "down", comment=comment)
```

- A trace has one feedback: sending another replaces it, and `"none"` takes it
  back, as when somebody presses a pressed button. Feedback may arrive before
  its trace does.
- `pulse.current_trace_id()` is `None` outside a trace and in one that is not
  recorded (sampled out, or Pulse is off), and feedback for `None` does nothing.
- A comment is masked by Privacy Shield, cut to 2,000 characters, and left out
  when content capture is off. The rating is sent either way.
- Feedback goes out in the background with the same retries as spans. A value
  Pulse cannot use, such as a trace id somebody made up, is a warning in the
  log; the call never raises.
- The clicks come from your users, so give your own endpoint the login check
  and the rate limit the rest of your app has. Design notes:
  [decision 0051](../../docs/decisions/0051-user-feedback.md).

## Guarantees

- **Never breaks your app.** SDK errors are caught and logged on the `pulse`
  logger; if Pulse is down, your code runs exactly as before. The one exception
  is the one you ask for: a Budget Guard `block` policy raises
  `BudgetExceeded` once a budget is used up.
- **Never blocks.** Spans are queued and sent from a background thread every
  2 seconds or 100 spans, gzip-compressed, with retries that honour
  `Retry-After`. The queue is bounded; when it is full the oldest spans are
  dropped and counted.
- **No-op until configured.** Without `init()` and an API key, spans cost
  almost nothing and send nothing — safe in tests and scripts.
- **Async-aware.** Context propagates with `contextvars`, so nesting survives
  `await` and `asyncio` tasks. `trace` and `span` work as decorators on sync
  and async functions, and as `with` / `async with` blocks.
- **Every span fits the ingest contract.** Pulse rejects a whole batch when one
  span is invalid, so the SDK cleans each span before it is queued: names lose
  control characters, attributes are cut to 64 values within 16 KiB, and
  content is copied when captured. Content over 32 KiB is replaced by a
  preview marker, and requests are split to stay under 1 MiB.

## Privacy Shield

On by default. Before anything leaves your process, captured content (prompts,
outputs, error messages, text attributes, user and session references, trace
metadata) is scanned and each finding is replaced by a placeholder:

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
  only sees the traces can recover or brute-force the value. The key is derived
  from your API key; set `PULSE_PRIVACY_KEY` (or `PrivacyShield(key=...)`) to
  keep placeholders stable when you rotate keys.
- **Only the recorded copy is masked.** Your provider still receives the real
  request.
- Each span counts what was masked (`pulse.privacy.email: 2`, …) so the dashboard
  can show what was blocked, by type, without ever seeing the values.
- Patterns cannot find everything (names and street addresses, for example). Add
  your own patterns, a `redact` function, or turn content capture off:

```python
pulse.init(
    privacy=pulse.PrivacyShield(
        detect=["secret", "jwt", "email", "card"],  # default: all
        patterns={"order": r"ORD-\d{6}"},  # → <order:…>
        redact=lambda text: text.replace("Acme Corp", "<client>"),  # runs last; if it raises, the text is dropped
    )
)
```

## Budget Guard

Set a monthly or daily budget for the project in the dashboard and choose what
happens once it is used up. The SDK applies that policy to every call made
through a wrapped client:

| Policy | What the call does | On the span |
|---|---|---|
| `warn` | Runs as asked; a warning is logged on the `pulse` logger (at most once a minute) | `pulse.guard.action = "warn"` |
| `downgrade` | Goes to the cheaper model paired with it in the dashboard, such as `gpt-4.1` → `gpt-4.1-mini`; a model without a pair is only warned about | `"downgrade"`, and `pulse.guard.requested_model` |
| `block` | Raises `pulse.BudgetExceeded` instead of calling the provider | `"block"`, recorded as a failed span |

```python
try:
    reply = client.chat.completions.create(model="gpt-4.1", messages=messages)
except pulse.BudgetExceeded as error:
    # error.period is "day" or "month"; error.spent_usd and error.limit_usd say by how much
    reply = cached_answer_or_apology(error)
```

- **It never waits for Pulse.** The budget's state is fetched in the background
  at start-up and every 30 seconds after, and each call reads the last answer.
- **It fails open.** Until the first answer, and whenever Pulse cannot be
  reached for more than three refreshes, calls run as asked. Pass
  `guard_on_error="closed"` to treat an unreachable Pulse as a used-up budget
  instead: the last policy seen applies, or `block` if none was.
- **It is a brake, not a quota.** Spend is evaluated every 30 seconds and the
  SDK refreshes every 30 seconds, so a burst can overshoot a limit by up to
  about a minute of calls.
- Dated model ids (`gpt-4.1-2025-04-14`, `claude-sonnet-4-5-20250929`) and
  Gemini's `models/` prefix match their pair. Every span the guard touched
  carries `pulse.guard.action`, `pulse.guard.reason` (`exceeded`, or
  `unreachable` with `guard_on_error="closed"`) and `pulse.guard.period`, and
  the dashboard marks it in the request's waterfall.

## Keep the key on the server

A Pulse API key can only send spans and user feedback to its project and read
that project's Budget Guard state, but anyone who holds it can do so. Keep it
in your server's environment, never in a browser bundle or a mobile app. If a
key leaks, revoke it in the project's settings: Pulse refuses it at once.

## Configuration

| Argument | Environment | Default |
|---|---|---|
| `api_key` | `PULSE_API_KEY` | — (nothing is sent without it; whitespace and paste leftovers around it are ignored) |
| `endpoint` | `PULSE_ENDPOINT` | `http://localhost:8080` |
| `sample_rate` | `PULSE_SAMPLE_RATE` | `1.0` (decided once per trace) |
| `capture_content` | `PULSE_CAPTURE_CONTENT` | `true` — set `false` to send metadata only |
| `privacy` | `PULSE_PRIVACY` | `true` — Privacy Shield with every detector; `False` or a `PrivacyShield(...)` |
| `privacy_key` | `PULSE_PRIVACY_KEY` | derived from the API key |
| `enabled` | `PULSE_ENABLED` | `true` |
| `guard` | `PULSE_GUARD` | `true` — fetch the budget's state and apply its policy |
| `guard_on_error` | `PULSE_GUARD_ON_ERROR` | `"open"` — calls run as asked when Pulse cannot be reached; `"closed"` applies the policy instead |

Call `pulse.flush()` before a short-lived process exits if you cannot wait for
the automatic flush at interpreter shutdown.
