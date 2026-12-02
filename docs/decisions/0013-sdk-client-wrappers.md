# 0013. SDK client wrappers: shape-detected proxies

- **Status:** accepted
- **Date:** 2026-12-03

## Context

`pulse.wrap(client)` must record every call made through an OpenAI, Anthropic or
Google Gen AI client (architecture §5) while the SDK keeps zero runtime
dependencies, never breaks the application, and survives provider SDK releases.
Streams matter as much as plain calls: most chat UIs stream, and time to first
token is one of the numbers users care about most.

## Decision

- **No provider imports.** A client is recognised by its shape, the attribute
  path of its main method (`chat.completions.create`, `messages.create`,
  `models.generate_content`). The provider name comes from the client's top-level
  module (`openai`, `anthropic`, `google`) and can be overridden, so
  OpenAI-compatible SDKs work too. Unrecognised clients are returned unchanged.
- **A transparent proxy, not monkey-patching.** `wrap` returns a proxy that
  forwards every attribute and intercepts only the listed methods. The user's
  client object and the SDK classes are never modified, so wrapping one client
  cannot affect another. `with_options()`/`copy()` results and the context
  manager stay instrumented. The cost is that `isinstance(wrapped, OpenAI)` is
  false, which we document.
- **Async by result, not by signature.** OpenAI's async methods are plain
  functions that return a coroutine, so the wrapper checks whether the result is
  awaitable instead of inspecting the method.
- **Streams are wrapped, never buffered.** Chunks pass through unchanged; an
  accumulator per provider rebuilds text, tool calls, usage and finish reason. The
  span ends when the stream is exhausted, fails, is closed, or is collected
  (marked `pulse.stream.incomplete`). The wrapper never adds
  `stream_options.include_usage` to OpenAI requests: some compatible servers
  reject unknown options, and a changed request is a way to break the app.
- **Provider-neutral output** `{"role", "content", "tool_calls"}`, so the trace
  view, the Model Swap Simulator and Replay compare models without per-provider
  code. Inputs keep each provider's native message format.
- **Model ids:** OpenAI and Anthropic record the model the response reports
  (dated snapshots, resolved Azure deployments); PriceBook strips date suffixes.
  Gemini keeps the requested id and stores `model_version` as an attribute,
  because preview versions do not match price-table ids.
- **Tokens:** Gemini thinking tokens are added to output tokens (they are billed
  as output). Cache and reasoning counts are attributes; until the price table
  models cache discounts, cost uses input and output tokens at list price.
- **Tests use fakes that mirror each SDK's object model** with fixtures in the
  providers' documented formats (`sdk/python/tests/fixtures`). The real SDKs are
  not test dependencies, because they pull in MPL-2.0 packages (`certifi`,
  `tqdm`) that the licence policy excludes.

## Consequences

- Adding a provider means adding a shape and its adapters; nothing else changes.
- A provider SDK that renames a method silently stops being recorded rather than
  breaking; the generic `pulse.span` keeps working, and the fixtures make such a
  change easy to reproduce.
- Recording costs one JSON-safe copy of the prompt per call (bounded at 32 KiB),
  and nothing at all while Pulse is not configured or the trace is not sampled.
