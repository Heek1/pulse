# 0017. Read traces with keyset pages and metrics from merged histograms

- **Status:** accepted
- **Date:** 2026-12-04

## Context

The dashboard needs a traces list with filters, one trace as a waterfall, and
cost and latency per model over time. Telemetry lives in tables partitioned by
retention class and storage day (decision 0008); spans and traces are written
by the worker, rollups hold a latency histogram per minute. Reads must stay
fast at millions of spans, must never cross tenants, and must not turn filter
text into SQL, because Ask Pulse (Milestone 5) will produce filters from model
output.

## Decision

- **Typed filters, fixed SQL.** A request becomes a `TraceFilter` record (time
  window, status, provider, model, tags, user, session, name). The query layer
  appends only constant SQL fragments and passes every value as a parameter;
  name search escapes `%`, `_` and `\`. Ask Pulse will produce the same record.
- **Always time-bounded.** Every list has a window of at most 92 days (default:
  the last 24 hours) on `started_at`, and the storage-day slack of decision 0008
  (`date(from) − 1 … date(to) + 2`) so PostgreSQL prunes partitions at plan time.
- **Keyset pagination** on `(started_at, trace_id)` descending, with an opaque
  24-byte base64url cursor. One extra row tells whether a next page exists. A
  cursor only moves a position; the project and filters always come from the
  request, so a forged cursor reveals nothing. Ties on `started_at` are broken
  by `trace_id`, so pages never repeat or skip a trace.
- **Model and provider filters** use `EXISTS` on the trace's own spans,
  constrained to the trace's partition; the list shows each trace's models from
  the same partition.
- **One trace, two requests.** `GET …/traces/{traceId}` returns the trace and up
  to 2 000 spans in waterfall order (depth-first, siblings by start time, with a
  depth). Prompts, outputs and attributes (up to 32 KiB and 16 KiB per span)
  come one span at a time from `GET …/spans/{spanId}`, so a long agent run does
  not ship megabytes the user never opens. Parent ids come from clients, so
  spans with a missing parent become roots and cycles are listed once.
- **Finding a trace's partition:** lists return `startedAt`; passing it as `at`
  narrows the lookup to the days around it. Without `at` the lookup probes the
  primary-key index of each day in the longest retention, which is still an
  index lookup per partition. A trace whose spans arrived more than two days
  apart has two rows; they are combined like the worker combines batches.
- **Metrics from rollups only.** `GET …/metrics/models` sums per-minute rollups
  into buckets of 1 minute to 1 day (`date_bin`, at most 500 points per series,
  automatically about 200). Histograms are summed in SQL by a new aggregate,
  `pulse_sum_histograms`, and p50/p95 are read from the merged histogram, within
  one histogram bucket (about 9 %) of the exact value. Totals, a series for all
  models, totals for up to 100 models (costliest first) and series for the 8
  costliest are returned in one response.
- **Access:** members of the project's organisation read; anyone else gets
  `404 not_found` before parameters are even validated (decision 0016). Every
  query is scoped by the project id that passed the access check, and a trace
  or span id is only ever looked up inside that project.
- **Bounded cost:** a 15-second command timeout on every dashboard query;
  page size at most 100.

## Consequences

- Lists stay index-driven at any data volume; total counts are not offered
  (they would need a scan).
- A trace that keeps receiving spans may move between pages while someone pages
  through, because its start can move earlier. This is accepted for live data.
- Data that arrives more than two days after its event time is found only by
  windows that cover its receipt day (decision 0008).
- Percentiles are approximations within one histogram bucket; averages and
  totals are exact.
