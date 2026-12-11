# 0032. A TypeScript SDK that mirrors the Python one

- **Status:** accepted
- **Date:** 2026-12-07

## Context

Most LLM applications that are not written in Python are written in
TypeScript, on Node.js. They can already post to the ingest API or point an
OpenTelemetry exporter at `/v1/traces` (decision 0030), but neither gives them
what the Python SDK does in two lines: wrapped model clients, Privacy Shield
before anything leaves the process, and a sender that never gets in the way.

## Decision

- **Same model, same guarantees.** `init`, `wrap`, `trace`, `span`, `flush`
  and `shutdown` work as in the Python SDK: no-op until configured, never
  throws into the app, never blocks, and every span is cleaned to fit the
  ingest contract (decision 0010) before it is queued. The `PULSE_*`
  environment variables mean the same.
- **Callbacks instead of `with`.** `trace(options, fn)` and `span(options,
  fn)` run `fn` inside the span and return what it returns; a promise ends the
  span when it settles. The current span follows `await` through Node's
  `AsyncLocalStorage`, the counterpart of Python's `contextvars`.
- **Privacy Shield gives the same placeholders.** The detectors, their order,
  the checks (Luhn, IBAN mod 97) and the HMAC key derivation are the Python
  SDK's (decision 0014), so one customer's email becomes the same `<email:…>`
  whichever SDK saw it. Tests pin placeholders computed by the Python SDK.
- **Wrapped clients are recognised by shape** (decision 0013). OpenAI and
  compatible clients (Azure, Groq, …) for `chat.completions.create`,
  `responses.create` and `embeddings.create`; Anthropic for `messages.create`.
  The provider SDKs are never imported. A call returns the provider's own
  promise object behind a proxy, so its extra methods (`withResponse()`,
  `asResponse()`) still work; `await` hands back the response, or a stream
  that is recorded as it is read and passes every chunk through unchanged.
- **ESM only, Node.js 22.12 or later, no runtime dependencies.** Node 22 and
  24 are the supported release lines, and from 22.12 both load ES modules from
  `require`, so CommonJS apps can use the SDK too.
  The sender uses the global `fetch` and `node:zlib`; Privacy Shield uses
  `node:crypto`.
- **Published as `pulse-llm`.** `pulse-sdk` is taken on both npm and PyPI by
  unrelated projects; `pulse-llm` is free on both, so both SDKs use it (the
  Python import stays `pulse`). Publishing waits for the maintainer's registry
  accounts.

## Consequences

- Budget Guard (decision 0026) was not in the first version: wrapped calls were
  recorded but never downgraded or blocked. It arrived in 0.3.0 with the same
  `/v1/guard` contract, the same policies and the same span attributes as the
  Python SDK. A blocked call rejects with `BudgetExceeded` rather than throwing,
  because every wrapped method returns a promise. The state is fetched with
  `node:http` on a socket that does not keep the process alive; the global
  `fetch` cannot cancel a connection still being opened, which held a script
  that had finished for over 20 seconds when Pulse's address did not answer.
- Gemini's `@google/genai` client was not wrapped in the first version. Since
  0.3.0 `models.generateContent` and `models.generateContentStream` are, with
  the Python SDK's mapping: thinking tokens count as output, the cache read is
  part of the input, and the span keeps the requested model id.
- Browsers and edge runtimes without `node:` modules are out of scope: the
  SDK sends with an API key, which belongs on a server.
- A stream read only through `tee()` or `toReadableStream()` is passed through
  but not recorded. A stream that is dropped unread sends its span only if it
  is garbage-collected before the process ends (a `FinalizationRegistry`, the
  counterpart of the Python SDK's `__del__`).
