# 0011. Stream consumer and batch writer

- **Status:** accepted
- **Date:** 2026-12-02

## Context

Workers move accepted batches from the Redis stream into PostgreSQL. Each entry
may be delivered more than once (a worker can crash after committing but before
acknowledging), several workers share the stream, and ingest backpressure reads
the stream's length as "work not yet done".

## Decision

- **Consumer group** `pulse-workers`, created from the beginning of the stream so
  batches accepted before the first worker started are kept. Up to 50 entries are
  read per poll; an empty stream is polled every 250 ms (StackExchange.Redis does
  not support blocking reads on its shared connection).
- **Acknowledge after commit, then delete.** `XACK` and `XDEL` run only after the
  database transaction commits, so a crash loses nothing; deleting acknowledged
  entries keeps `XLEN` equal to the backlog that ingest backpressure watches.
- **One transaction per poll:** binary `COPY` into a temporary staging table,
  `INSERT … SELECT … ON CONFLICT DO NOTHING RETURNING`, then trace and rollup
  upserts computed in C# from the returned rows only (decision 0008). Redelivery
  is therefore a no-op, and the aggregation logic is pure and unit-tested.
- **Storage day per trace** comes from Redis (`SET` if absent, two-day lifetime),
  proposed as the UTC day the batch was received. Spans older than their retention
  are skipped, a far-future day (skewed clock) is clamped to today, and missing
  daily partitions are created on demand, so a worker catching up after an outage
  never fails on partition maintenance timing.
- **Pricing** uses the price in force when the span *started*. Dated and prefixed
  model ids (`gpt-4.1-2025-04-14`, `claude-sonnet-4-5-20250929`,
  `models/gemini-2.5-pro`) fall back to their base id; nothing else is guessed,
  so `gpt-4.1-mini` is never priced as `gpt-4.1`. Unknown models are stored with
  no cost rather than a wrong one.
- **Unreadable entries** (unknown version, malformed envelope) go straight to the
  dead-letter stream with the error. Entries whose *write* fails stay pending and
  are retried; repeated failures and abandoned entries are handled by the
  reliability work that follows (`XAUTOCLAIM`, dead-lettering after three tries).

## Consequences

- Throughput is bounded by one transaction per 50 requests per worker; more
  workers scale it linearly until PostgreSQL is the limit.
- A failing batch blocks only its own entries; others continue, because the
  consumer reads new entries on every poll.
