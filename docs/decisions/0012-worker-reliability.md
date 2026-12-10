# 0012. Worker reliability: takeover, isolation, dead letters

- **Status:** accepted; where dead letters are kept is replaced by [0041](0041-dead-letters-per-project.md)
- **Date:** 2026-12-02

## Context

Decision 0011 acknowledges entries only after they are stored, so nothing is
lost — but entries can still get stuck: a worker may crash after reading a batch,
one malformed entry may make a whole batch fail forever, and a database outage
makes every batch fail for a while. The architecture asks for dead-lettering
after three failures and recovery with `XAUTOCLAIM`.

The obvious implementation — count deliveries (`XPENDING`'s delivery counter)
and dead-letter after three — has a serious flaw: during a three-minute
PostgreSQL outage every pending entry is delivered three times, and perfectly
good data ends up in the dead-letter stream.

## Decision

- **Takeover:** before reading new entries, each poll claims entries that have
  been pending for longer than `ClaimIdleMilliseconds` (60 s) with `XAUTOCLAIM`
  — those of crashed workers and this worker's own failed ones.
- **Isolation:** when a batch fails with a non-transient error, its entries are
  stored one at a time, so the good ones are acknowledged and only the culprit
  stays pending.
- **Only data failures count.** A Redis hash (`spans:failures`, entry id →
  count, forgotten after a day) is incremented only for non-transient errors.
  Errors where the server answered (`PostgresException`, bad data, bugs) count;
  connectivity failures (transient `NpgsqlException`, socket and I/O errors,
  timeouts, Redis connection errors) are rethrown without counting, the loop
  backs off, and the entries are retried later.
- **Dead letters:** at `MaxFailures` (3) — or immediately for an unreadable
  entry — the entry moves to `spans:dead` with its id, the error (truncated to
  1 000 characters, never a stack trace), the failure count and the original
  body, so it can be inspected and replayed.
- Completed entries are acknowledged in a `finally` block, so a transient error
  in the middle of a batch never causes finished work to be repeated.

## Consequences

- A PostgreSQL outage of any length delays storage but never loses or
  dead-letters data; the stream absorbs the backlog and ingest backpressure
  protects Redis.
- A poison entry costs three attempts spread over about three minutes, then
  stops consuming resources; the dead-letter view (dashboard, Milestone 3) shows
  it with its error.
- The failure classification is the safety-critical piece and is pinned by a
  test that fails if timeouts are ever counted as data failures.
