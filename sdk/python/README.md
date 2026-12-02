# pulse-sdk

Python SDK for [Pulse](https://github.com/Heek1/pulse): observability for LLM
applications. Zero runtime dependencies, Python 3.11+.

```python
import pulse

pulse.init(api_key="pk_...")  # or set PULSE_API_KEY


@pulse.trace(name="answer_ticket", user_ref="user-42", tags=["support"])
def answer(ticket: str) -> str:
    with pulse.span("search", kind="retrieval") as span:
        span.set_attribute("documents", 5)
    with pulse.span("chat.completions", kind="llm") as span:
        span.set_model("openai", "gpt-4.1")
        span.set_usage(input_tokens=812, output_tokens=164)
        return "It ships tomorrow."
```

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
