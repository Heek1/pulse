# 0037. Project deletion and instant key revocation

- **Status:** accepted
- **Date:** 2026-12-08

## Context

An owner must be able to delete a project and everything Pulse holds for it:
the privacy promise is "data export and deletion endpoints for a project", and
export has existed since decision 0031. Until now a project could only be
emptied by waiting for retention.

A project's data lives in two places. The relational rows (keys, budget, alert
rules with their events and deliveries, provider keys) have foreign keys to
`projects` with `ON DELETE CASCADE`. The telemetry (`spans`, `traces`,
`rollups_minute`, `privacy_rollups_hour`) deliberately has none (decision
0008): a busy project has millions of rows spread over daily partitions, and
one `DELETE` over all of them would hold locks and write WAL for minutes inside
a request.

Deleting a project also has to stop its keys. API keys are verified with
Argon2id once and then cached for 60 seconds by digest (decision 0009), on
every API instance separately. Revoking a key has so far meant "ingest refuses
it within 60 seconds", which the threat model listed as a residual risk; a
deleted project's keys would have the same minute of grace.

## Decision

### Deleting a project

- `DELETE /v1/projects/{id}?confirm={slug}`, owners only. `confirm` must be the
  project's slug, so a stray or replayed request without it deletes nothing;
  the dashboard asks the owner to type it.
- One transaction removes the project row (the database cascades to keys,
  budget, alert rules, events, deliveries and provider keys), inserts a
  tombstone into `deleted_projects` (project id, organisation id, time), and
  appends `project.deleted` with the project's name and slug to the audit log.
  The audit log keeps every entry about the project: it belongs to the
  organisation and has no foreign key to projects (decision 0024).
- After the commit the API announces the deletion (below), so the project's
  keys stop at once.

### Removing the telemetry

- A worker service (`ProjectPurgeService`) takes the oldest tombstone with
  `FOR UPDATE SKIP LOCKED`, so several workers never purge the same project,
  and deletes up to 10,000 rows per telemetry table through the primary key.
  Each pass is its own short transaction; passes follow each other at once
  while rows remain, and the service looks for new tombstones every 30
  seconds. A pass that finds nothing left deletes the tombstone.
- Until the purge finishes, the rows are unreachable: every query, export and
  chart needs the project, and the project is gone.

### No span arrives after the tombstone

Spans already accepted into the Redis stream, or sent with a key still cached
somewhere, could otherwise be stored after the purge finished and stay forever.
The batch writer therefore inserts only spans whose project row it can lock
`FOR KEY SHARE`, held until its transaction commits:

- a batch that locked the project first makes the delete wait for its commit,
  so its rows exist before the tombstone does and the purge removes them;
- a batch that starts after the delete finds no row and drops the project's
  spans, while the rest of the batch is stored.

This is the lock a foreign key check takes, taken once per project and batch
rather than once per row.

### Instant key revocation

- `ApiKeyAuthenticator.Forget` drops cached verifications covered by a
  revocation: one key (`key:<id>`) or every key of a project
  (`project:<id>`). A generation counter stops a verification that started
  before the revocation from being cached after it.
- The API instance that revokes a key or deletes a project forgets at once and
  publishes the revocation on the Redis channel `{prefix}keys:revoked`; every
  API instance listens (`KeyRevocationListener`) and forgets too.
- If Redis is unreachable at that moment the change still commits and the
  other instances fall back to the 60-second cache, as before; the instance
  that made the change refuses the key at once regardless.

## Consequences

- An owner can delete a project from the API (and the dashboard), with the
  data gone within minutes, without blocking ingest or the dashboard.
- Revoked keys and deleted projects' keys stop working on every instance as
  soon as the message arrives, typically in milliseconds; the residual
  "revocation takes up to 60 seconds" is closed.
- Each ingest batch takes one row lock per project it holds, which writes the
  locker into the project row; at the measured 40,000 spans per second
  (about 800 batches) this is negligible next to the spans themselves.
- A deleted project's slug is free again at once; a new project with the same
  slug gets a new id, so nothing of the old one can show up in it.
- Deleting an organisation is not offered yet; an owner deletes its projects
  one by one.
