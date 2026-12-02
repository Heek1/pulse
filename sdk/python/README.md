# pulse-sdk

Python SDK for [Pulse](https://github.com/Heek1/pulse): observability for LLM
applications. Zero runtime dependencies, Python 3.11+.

```python
import pulse
from openai import OpenAI

pulse.init(api_key="pk_...")  # or set PULSE_API_KEY
client = pulse.wrap(OpenAI())  # every model call becomes a span


@pulse.trace(name="answer_ticket", user_ref="user-42", tags=["support"])
def answer(ticket: str) -> str:
    with pulse.span("search", kind="retrieval") as span:
        span.set_attribute("documents", 5)
    response = client.chat.completions.create(
        model="gpt-4.1-mini", messages=[{"role": "user", "content": ticket}]
    )
    return response.choices[0].message.content
```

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
- Prompt caching and reasoning token counts are recorded as attributes
  (`pulse.usage.cache_read_tokens`, `pulse.usage.reasoning_tokens`, …). Cost is
  computed from input and output tokens at list price.

For any other call, a `with pulse.span("...", kind="llm") as span:` block with
`span.set_model(...)` and `span.set_usage(...)` records the same fields. Design notes:
[decision 0013](../../docs/decisions/0013-sdk-client-wrappers.md).

## Guarantees

- **Never breaks your app.** SDK errors are caught and logged on the `pulse`
  logger; if Pulse is down, your code runs exactly as before.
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

## Configuration

| Argument | Environment | Default |
|---|---|---|
| `api_key` | `PULSE_API_KEY` | — (nothing is sent without it) |
| `endpoint` | `PULSE_ENDPOINT` | `http://localhost:8080` |
| `sample_rate` | `PULSE_SAMPLE_RATE` | `1.0` (decided once per trace) |
| `capture_content` | `PULSE_CAPTURE_CONTENT` | `true` — set `false` to send metadata only |
| `enabled` | `PULSE_ENABLED` | `true` |

Call `pulse.flush()` before a short-lived process exits if you cannot wait for
the automatic flush at interpreter shutdown.
