# 0008. Telemetry storage layout

- **Status:** accepted
- **Date:** 2026-12-02

## Context

The architecture sketched `traces` and `spans` partitioned by day on
`started_at`, a primary key of `(project_id, span_id, started_at)`, per-project
retention "by dropping partitions", and per-minute rollups with `p50_ms` and
`p95_ms`. Building it exposed four problems:

1. **Spans arrive finished, so the root span usually arrives last.** A trace's
   `started_at` keeps moving earlier as spans arrive. With `started_at` as the
   partition key, a trace that crosses midnight would get two trace rows, and an
   upsert keyed on it cannot find the existing row.
2. **Partitions are shared by all projects**, so dropping a daily partition
   expires every project at once; a project with 7-day retention and one with
   90-day retention cannot both be served by `DROP TABLE`.
3. **Percentiles are not additive.** Spans for the same minute arrive in several
   batches; a stored p95 cannot be combined with the p95 of a later batch.
4. **Retries must never double-count** span counts, tokens or cost on the trace
   and rollup rows, not only on the span rows.

## Decision

- **Two-level partitioning:** `traces` and `spans` are `PARTITION BY LIST
  (retention_days)` with one child per allowed period (1, 7, 30, 90 days), each
  `PARTITION BY RANGE (day)` with one child per day. Expiring data is a
  `DROP TABLE` of a daily partition of one retention class.
- **`day` is a storage bucket, not event time:** the UTC day on which the trace
  was *first received*, assigned once per trace by the worker (atomically, via
  Redis `SET NX`) and reused for every later span of that trace. A trace and all
  its spans therefore share one partition and expire together. `started_at`
  keeps the real event time for display and queries; time-range queries add a
  small `day` slack (`date(from) − 1 … date(to) + 2`) to keep partition pruning
  without missing late-arriving data.
- **Retention is measured from receipt:** a class keeps at least N full days
  and drops a day within the following 24 hours. A project's retention change
  applies to traces that start arriving after it.
- **Idempotency key** `(project_id, trace_id, span_id, day, retention_days)`.
  The worker inserts spans via a staging table with `ON CONFLICT DO NOTHING …
  RETURNING`, and derives trace and rollup increments **only from the rows that
  were actually inserted**, so a retried batch adds nothing anywhere.
- **Rollups store a latency histogram** (`integer[]`, log-spaced buckets) instead
  of p50/p95. Merging batches is an element-wise sum
  (`pulse_merge_histograms`); percentiles are computed at read time with an
  error bounded by the bucket width.
- **Compact identifiers:** `trace_id` is a `uuid` (the 16-byte W3C/OpenTelemetry
  trace id; its hex form equals the uuid text without dashes) and `span_id` a
  `bigint` (the 8-byte span id). The API speaks lowercase hex.
- **No foreign keys from telemetry tables to `projects`:** every row's
  `project_id` comes from the authenticated API key, and a foreign key would add
  a lookup to every `COPY`ed row. Project deletion (M6) removes telemetry
  explicitly.
- **Partition maintenance** (`PartitionManager`) runs in the `migrate` command
  and hourly in the worker: it creates the partitions for yesterday through two
  days ahead and drops expired ones, under a PostgreSQL advisory lock with a
  5-second `lock_timeout` so several workers never collide or stall ingestion.

## Consequences

- Retention of any class costs one `DROP TABLE` per day; there is no vacuum
  debt from mass deletes.
- About 130 partitions per table at steady state (1 + 7 + 30 + 90 days plus a few
  ahead) — well within what PostgreSQL plans quickly with pruning.
- Queries must always include a time range so that `day` pruning applies; the
  query layer adds it, and an unbounded query is rejected.
- Data that arrives more than two days after its event time is stored but only
  found by queries whose range covers its receipt day. This is documented and
  acceptable for an observability product.
