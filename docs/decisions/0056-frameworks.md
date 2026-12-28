# 0056. LangChain, LangGraph and the Vercel AI SDK

- **Status:** accepted
- **Date:** 2026-12-28

## Context

Many apps never hold an OpenAI or Anthropic client. LangChain, LangGraph or the
Vercel AI SDK makes the calls, so `pulse.wrap(client)` has nothing to wrap. The
frameworks report what they do, each in its own way: LangChain through callback
handlers, the AI SDK through a telemetry interface, and both through
OpenTelemetry.

Pulse already took their OpenTelemetry spans (decision 0030). Two things were
wrong with them. The span of an agent repeats the tokens of every call inside
it, and Pulse added those to the trace a second time, with their price. And the
AI SDK before version 7 uses names of its own for most of what matters.

## Decision

- **Only model calls are counted.** Over OTLP, tokens become a span's tokens
  only when its kind is `llm`. On an agent or a step they stay attributes.
- **The AI SDK's older names are read.** `ai.*` attributes are rewritten to the
  GenAI conventions before anything else looks at the span. Request headers are
  dropped, because apps put keys in them, and so are embedding vectors.
- **An agent's name names its trace.** The AI SDK calls every root span
  `invoke_agent gpt-4.1`; `gen_ai.agent.name` says which feature it was.
- **A model belongs to its maker, whoever sells it.** The AI Gateway and
  OpenRouter name models `openai/gpt-5`. Pulse records OpenAI's `gpt-5`, so the
  call has a price and stands beside the same model called directly.
- **The SDKs plug into the frameworks directly**, and this is the way the docs
  recommend. OpenTelemetry sends prompts as they are. The SDKs mask them first,
  put the framework's steps in the same trace as the app's own, and add the
  prompt version:

  | | |
  |---|---|
  | LangChain, LangGraph in Python | `pulse.langchain.instrument()`, or `PulseCallbackHandler` for one call |
  | LangChain, LangGraph in TypeScript | `langchainHandler()` from `pulse-llm/langchain` |
  | Vercel AI SDK 7 | `registerTelemetry(pulseTelemetry())` from `pulse-llm/ai-sdk` |

- **No new dependency.** The Python module imports `langchain-core`, which its
  users have, and only when it is imported itself. The TypeScript ones import
  nothing: they are plain objects with the methods the framework calls.
- **The app's steps nest where they run.** A tool that calls `pulse.span` or a
  wrapped client is recorded under the tool's span. LangChain keeps the running
  step in a context of its own, so the SDK reads it there. Setting Pulse's own
  context from a callback would leak: some callbacks run in a copy of it.
- **One Pulse per process.** Next.js bundles `instrumentation.ts` apart from the
  routes, so an app there holds two copies of the TypeScript SDK, and `init` in
  one did not count in the other. The active client, the current span and prompt,
  and the logger now live on `globalThis`, by the SDK's version.
- **LangChain's plumbing is left out.** Prompt templates, output parsers and
  unnamed sequences are runs of their own in LangChain. Pulse records the root,
  model calls, tools, retrievers, graph nodes and chains with a name, and hangs
  what is inside a skipped run on the nearest recorded one. A failure in
  plumbing still fails the step around it.

## Consequences

- Traces of agents sent over OTLP cost what their calls cost. Those stored
  before keep the doubled numbers.
- An OTLP agent span whose calls are not traced, as with an agent hosted by a
  provider, counts no tokens. Its attributes still show them.
- **Budget Guard does not act on these calls.** It has to change or stop a call
  before it is made, and a listener can do neither. What the calls cost still
  counts towards the budget, and its alerts still fire. The guides say so.
- The AI SDK reports no end for a stream that is left without an abort signal, so
  its agent span is missing and its model call stands alone. The README says how
  to avoid it.
- In TypeScript the frameworks are test dependencies, so a new major version of
  one shows up as a failing Dependabot pull request. In Python they cannot be:
  LangChain installs MPL-2.0 packages, which the licence policy excludes
  (decision 0013). CI reports runs to the handler the way LangChain does, and
  `tests/test_langchain_real.py` checks the same with LangChain and LangGraph
  themselves. Run it before a release of the SDK.

## Alternatives

- **OpenTelemetry only.** Works today and stays supported, but prompts leave the
  process unmasked, which is what Pulse promises not to do.
- **Wrapping each framework's model classes.** It would let Budget Guard act, at
  the price of following the internals of three libraries.
- **Setting `LANGSMITH_ENDPOINT` to Pulse.** One variable and nothing to
  install, but it means copying an undocumented API of another product.
