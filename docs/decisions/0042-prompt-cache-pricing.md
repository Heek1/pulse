# 0042. Prompt cache tokens are priced

- **Status:** accepted
- **Date:** 2026-12-11
- **Amends:** [0013](0013-sdk-client-wrappers.md) (cost at list price only) and
  [0022](0022-model-swap-simulator.md) (Model Swap without cache discounts)

## Context

Anthropic, OpenAI and Google bill cached input differently from other input. A
token read from the provider's prompt cache costs 0.025× to 0.5× the input
price. A token written to it costs more than input: Anthropic charges 1.25× for
its default 5-minute lifetime and 2× for 1 hour; OpenAI charges 1.25× for its
default 30 minutes and 2.5× for 12 hours. Google bills reads only.

Pulse priced every input token at the input price, so its main number was wrong
for any app that caches:

- **OpenAI and Google** count cached tokens inside their input count. Pulse
  charged full price for them and overstated the cost.
- **Anthropic's** `input_tokens` is only the uncached remainder. The SDK sent
  that as `inputTokens`, so tokens read from or written to the cache were not
  counted at all, and Pulse understated the cost.

The SDKs already sent the cache counts as attributes (`pulse.usage.cache_read_tokens`,
`pulse.usage.cache_write_tokens`), but their meaning depended on the provider,
and nothing read them.

## Decision

- **One way to count, OpenTelemetry's.** A span's `inputTokens` counts every
  input token, cached ones included, as the GenAI semantic conventions say for
  `gen_ai.usage.input_tokens`. Cache use is told by three attributes, each a part
  of `inputTokens`:

  | Attribute | Counts |
  |---|---|
  | `gen_ai.usage.cache_read.input_tokens` | Input tokens read from the cache |
  | `gen_ai.usage.cache_creation.input_tokens` | Input tokens written to the cache, at any lifetime |
  | `pulse.usage.cache_creation.long_input_tokens` | Of those written, the ones with the provider's longer lifetime (Anthropic 1 hour, OpenAI 12 hours) |

  `gen_ai.usage.cache_write.input_tokens` (the Anthropic SDK's own
  instrumentation) is read as the second and
  `anthropic.usage.cache_creation.ephemeral_1h_input_tokens` as the third, so
  OTLP spans from it are priced too.
- **Attributes, not new span fields.** The span API rejects unknown fields
  ([decision 0010](0010-ingest-endpoint.md)). An SDK that sent new fields would
  have every older Pulse server reject its batches; attributes are accepted by
  all of them, and OTLP spans carry these names already.
- **The old attribute names are not read.** The `pulse.usage.cache_*_tokens`
  sent by SDK 0.1 come, for Anthropic, with an `inputTokens` that leaves them
  out, so taking them as parts of `inputTokens` would price the wrong tokens.
  Spans from SDK 0.1 are priced as before.
- **Counts are checked, not trusted.** A count that is not a whole number from
  0 to 10,000,000 is ignored. Reads are capped at `inputTokens`, writes at what
  is left, and long writes at the writes, so a cache count can lower or raise a
  span's cost but never price more tokens than the span has.
- **Three more prices per row.** `model_prices` gains `cache_read_per_mtok`,
  `cache_write_per_mtok` (the provider's default lifetime) and
  `cache_write_long_per_mtok`, all optional. A missing price falls back: a read
  or a write to the input price, a long write to the write price, then the input
  price. A model with no cache prices therefore costs what it cost before.
- **The formula.** With `R` reads, `W` writes of which `L` are long, and `I`
  input tokens:

  ```
  cost  = (I − R − W) × input + R × read + (W − L) × write + L × long write + output tokens × output
  saved = I × input − ((I − R − W) × input + R × read + (W − L) × write + L × long write)
  ```

  `saved` is what the cache saved against paying the input price for every
  input token. It is negative when a call wrote more than it read, as the first
  call to a new prefix does.
- **Stored with the span.** `spans` gains `cache_read_tokens`,
  `cache_write_tokens` and `cache_saved_usd`; `rollups_minute` gains their sums.
  `cost_usd` still means what the call cost, so budgets, alerts and Ask Pulse
  use the cached price without changes. Spans stored before this change keep
  their cost.
- **Model Swap** prices the cached tokens of past calls at the candidate's own
  cache prices, assuming the candidate would have hit the cache as often. Spans
  keep no long-write count, so every write is priced at the candidate's
  default-lifetime write price.
- **The price list.** New rows valid from 2026-12-11 give every bundled model
  its cache prices where its provider publishes them, and add the providers'
  current models; existing rows are never edited. Models whose provider no
  longer lists a cached price (`gpt-4.1-nano`, `o4-mini`) get none. Gemini 3.6
  and 3.8 Flash have a second row from 2027-01-01, when their prices double.
- **The SDKs** (Python 0.2.0, TypeScript 0.2.1) send the attributes above. For Anthropic `inputTokens`
  becomes `input_tokens + cache_read_input_tokens + cache_creation_input_tokens`,
  the whole prompt Anthropic bills for; OpenAI and Google already count it that
  way. Against an older Pulse server an updated SDK still works: cached input is
  priced as input there.

## Consequences

- An app that caches sees the cost it is billed, and how much the cache saved
  or cost, per call and per model.
- Anthropic spans from these SDK versions show larger input counts than from SDK 0.1,
  because cached input is now counted.
- Not modelled: Google's per-hour storage price for explicit caches, the higher
  prices above a context length (Gemini Pro above 200K tokens, OpenAI above
  272K, Claude Haiku 5.5 above 100K) and batch or flex discounts. Pulse uses the
  standard, base-context prices.
- A price row is a list price; a negotiated discount is not known to Pulse.
