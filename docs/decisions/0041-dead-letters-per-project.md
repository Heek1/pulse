# 0041. Dead letters per project, in PostgreSQL

- **Status:** accepted; replaces where decision 0012 keeps dead letters
- **Date:** 2026-12-10

## Context

Decision 0012 moves an entry that fails three times because of its data (or
cannot be read at all) to the Redis stream `spans:dead`, with the error and the
original body, "so it can be inspected and replayed". Nothing ever read that
stream: the dashboard had no view of it, nobody could replay an entry, and the
architecture's promise that dead letters are "visible in the dashboard" was not
kept.

The stream also kept what Pulse promises to remove. The bodies hold span
content, yet the stream had no length limit and no expiry, and deleting a
project or reaching its retention left them in place. And it is one stream for
the whole instance, so a project's members could not have been shown their own
entries without reading everyone else's.

## Decision

- **Storage.** The worker writes dead letters to a `dead_letters` table, one row
  per stream entry: project, stream entry id (unique, so moving an entry twice
  stores it once), error (at most 1,000 characters, never a stack trace),
  failure count, the original body, and what can be read from it: when Pulse
  received it, how many spans and traces it holds and up to five span names.
  The row belongs to the project the API recorded on the stream entry; it is
  deleted with the project (foreign key, cascade).
- **Retention.** A dead letter is kept for the project's retention, but never
  more than 7 days after Pulse received it, and the hourly maintenance pass
  deletes it after that. Seven days is how long the API accepts a span after it
  started, so a later retry would find nothing to repair.
- **A cap per project.** At most 1,000 dead letters per project are kept. When a
  bug sends everything to the dead letters, the first ones explain it; the rest
  are counted (how many and when the last one was) but not stored. Two workers
  writing at the same moment can pass the cap by a few rows.
- **Nothing is kept without a project.** An entry with no project, or whose
  project was deleted in the meantime, is logged by entry id and error and
  counted, without its body. The API always records the project, so this
  happens only to a damaged entry.
- **Reading.** Members of the organisation list a project's dead letters, newest
  first, 50 at a time: when each was received and failed, the error, the
  failure count, the span and trace counts and the span names. The body is never
  sent to the browser. To look at the content, retry the entry: it becomes an
  ordinary trace.
- **Retrying.** An owner retries one dead letter or all of them, oldest first.
  The API appends the stored body to the ingest stream through the same script
  as ingest, so a full stream answers `429` and nothing is lost; the row is
  deleted after the append. The batch writer ignores spans it already stored,
  so a retry that runs twice stores nothing twice. An entry the worker cannot
  read comes back as a dead letter until a Pulse version that reads it runs.
- **Deleting.** An owner deletes one dead letter, or all of them with the
  counter of those not kept.
- **Audit.** Retries and deletions are recorded in the organisation's audit log
  as `dead_letters.retried` and `dead_letters.deleted`, with how many.
- **Upgrading.** On start, the worker moves whatever an older version left in
  `spans:dead` into the table under the same rules, then removes it from Redis.
- **Metrics.** `pulse.worker.dead_letters` counts each dead letter with
  `pulse.outcome` = `stored`, `over_limit` or `no_project`.

## Consequences

- Each project's members see what Pulse accepted but could not store, and an
  owner can repair it after fixing the cause, without access to Redis or the
  database.
- Dead letters follow the project's retention and are deleted with the project,
  like every other copy of its traces.
- Writing a dead letter now needs PostgreSQL. When PostgreSQL is unreachable
  the entry stays pending on the stream, as for any other transient failure, and
  is moved once the database answers.
- A runaway bug stores at most 1,000 bodies per project instead of filling
  Redis.
