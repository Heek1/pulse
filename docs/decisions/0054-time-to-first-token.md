# 0054. Time to first token

- **Status:** accepted
- **Date:** 2026-12-28

## Context

An app that streams its answers feels as fast as its first token, not as its
last one. Pulse showed only how long whole calls took, so a model that starts
to answer in 300 ms and writes for ten seconds looked slower than one that is
silent for four seconds and then answers at once.

The SDKs have recorded the time to the first token of every streamed call since
their first release, as the attribute `pulse.time_to_first_token_ms`. Nothing
read it: it was visible only in a span's raw attributes.

## Decision

- **Read from attributes, on `llm` spans.** The value is taken from the first
  of these that holds a number:

  | Attribute | Unit | Sent by |
  |---|---|---|
  | `pulse.time_to_first_token_ms` | ms | Pulse's SDKs |
  | `gen_ai.response.time_to_first_chunk` | s | OpenTelemetry's GenAI conventions |
  | `gen_ai.client.operation.time_to_first_chunk` | s | The Vercel AI SDK |
  | `ai.response.msToFirstChunk` | ms | The Vercel AI SDK before version 7 |

  So no SDK has to be updated, and spans sent over OTLP count too.
- **Checked, not trusted.** A value that is negative or longer than its call is
  left out. A value up to 1 ms past the end is a rounded one and counts as the
  whole call.
- **One column, one histogram.** `spans.first_token_ms` holds the value of a
  call. `rollups_minute.first_token_histogram` counts the calls of a minute and
  model in the same buckets as their latency
  ([decision 0017](0017-query-api-for-traces-and-metrics.md)), so percentiles of any window come
  from adding histograms up. It is empty while no call streamed, and the merge
  is then skipped, so a project that never streams pays nothing for it.
- **The number of calls that streamed is told.** `streamedCalls` stands beside
  the two percentiles in the API. A median over 3 of 10,000 calls says little,
  and the dashboard shows how many it covers.
- **Counted from the upgrade on.** Spans stored earlier keep the value in their
  attributes but are not read again: rebuilding the histograms of 90 days would
  rewrite every partition, for a measure that is useful within minutes.

## Consequences

- The Models page can chart the wait a person sees beside the time a call takes.
- An SDK other than Pulse's defines "first token" as its first chunk, which for
  some providers is an empty one. The number is then a little lower.
- A call through a proxy that buffers the response has a first token as late as
  its last one. The number is right: that is what its user waits for.
