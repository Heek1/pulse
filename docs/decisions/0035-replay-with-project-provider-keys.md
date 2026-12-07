# 0035. Replay with the project's own provider keys

- **Status:** accepted
- **Date:** 2026-12-07

## Context

A recorded LLM call answers "what happened"; the next question is "what
would another model have done?". Replay re-runs a recorded span on another
model, or with an edited prompt, and shows the two side by side: output,
tokens, cost and latency.

That needs a provider key, and the key must be the project's own: Pulse never
pays for a tenant's calls. A stored provider key is the most valuable secret
Pulse holds after its own database password: whoever reads it spends the
customer's money. Replay is also an outbound call that a tenant starts, so it
must not become a way into the network Pulse runs in, nor a way to burn the
customer's credits.

## Decision

### Provider keys

- **Per project, per provider.** One key for `openai` and one for
  `anthropic` (the provider names the price catalog uses). More providers can
  join later; each needs its own client.
- **Encrypted at rest.** Keys are stored in `provider_keys` as ASP.NET Data
  Protection ciphertext, under the key ring the API already keeps in
  PostgreSQL. The protector's purpose is `Pulse.Replay.ProviderKey.v1`,
  narrowed by the project id and the provider, so a ciphertext copied to
  another project's row, or to another provider, does not decrypt.
- **Never sent back.** The API returns a key's provider, a hint (its last four
  characters) and when it was set. No endpoint, log line, audit entry or
  span carries the key itself.
- **Owners set and remove keys; members see which exist.** Setting or
  removing a key is audit-logged (`provider_key.set`, `provider_key.removed`)
  with the provider only.
- **Validated by shape only.** A key is 20 to 512 printable ASCII
  characters without spaces. Pulse does not call the provider when a key is
  saved: the first replay shows whether it works.

### Replay

- **What is sent.** The prompt as Pulse stored it (after Privacy Shield, so
  masked values stay masked), or the owner's edited version of it, and a
  token limit: the span's recorded `max_tokens` when there is one, otherwise
  1,024, at most 8,192. Sampling settings are not carried over: they do not
  mean the same thing across models.
- **Text conversations only, for now.** System instructions and user and
  assistant turns made of text, in the shapes the SDKs and OpenTelemetry's
  GenAI conventions record (OpenAI chat and Responses, Anthropic Messages,
  Gemini contents, `gen_ai.input.messages`). A span with images, files, tool
  calls or tool results, or whose prompt was stored truncated, cannot be
  replayed, and the API says why.
- **Fixed endpoints.** OpenAI's chat completions and Anthropic's Messages API
  (through the official Anthropic SDK) at their public base URLs. Nothing in
  a request chooses where a call goes.
- **Fenced like webhooks** (decision 0028): the connection step resolves the
  host and refuses private, loopback, link-local and reserved addresses; no
  proxy, no redirects, a 10-second connect timeout, a 60-second limit for the
  whole call, at most 1 MiB of response, no retries.
- **Owner-only and rate-limited.** At most 10 replays a minute per project
  and 60 a minute for the whole instance, through the Redis limiter Ask Pulse
  uses (both configurable). Members can see what a replay would send, but
  only owners spend the key.
- **Every run is audit-logged** (`replay.run`) before the call goes out, so a
  call that hangs or crashes the process is still on record: the trace and
  span, provider, model, token limit and whether the prompt was edited, but
  no prompt or output. A run that fails is also logged by the API with the
  provider, the model and the kind of failure.
- **Not recorded as a span.** A replay is an experiment: it does not count
  towards the project's cost, budgets or alerts. The dashboard shows it and
  forgets it.
- **Errors in Pulse's words.** A provider's error body is never passed on:
  a rejected key, an unknown model, a rate limit, a timeout or an outage each
  map to one of Pulse's own failure kinds (`key_rejected`, `refused`,
  `rate_limited`, `timeout`, `provider_error`, `network`, `unreadable`), so
  nothing the provider echoes back (a key prefix, the prompt) reaches the
  browser or the logs.

## Consequences

- An owner can try a cheaper model on real traffic before switching, with the
  cost of both shown from the same price catalog.
- Reading `provider_keys` alone gives ciphertext. The Data Protection key ring
  lives in the same database (`data_protection_keys`), so a full database dump
  exposes the keys unless the operator protects the key ring as well; the
  threat model tracks that.
- Prompts with images or tool calls cannot be replayed yet; that is the first
  thing to extend.
- Changing the protector's purpose, or losing the key ring, makes every stored
  key unreadable; owners then set their keys again.
