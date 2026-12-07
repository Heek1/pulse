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

- Budget Guard (decision 0026) is not in the first version: wrapped calls are
  recorded but never downgraded or blocked. It follows with the same
  `/v1/guard` contract.
- Gemini's `@google/genai` client is not wrapped yet; its calls can be recorded
  with `span({ name, kind: "llm" }, fn)` and `setModel` / `setUsage`.
- Browsers and edge runtimes without `node:` modules are out of scope: the
  SDK sends with an API key, which belongs on a server.
- A stream read only through `tee()` or `toReadableStream()` is passed through
  but not recorded. A stream that is dropped unread sends its span only if it
  is garbage-collected before the process ends (a `FinalizationRegistry`, the
  counterpart of the Python SDK's `__del__`).
