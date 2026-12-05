# 0024. A hash-chained audit log per organisation

- **Status:** accepted
- **Date:** 2026-12-06

## Context

Owners change things that matter: who is a member, which keys can send data,
how long traces are kept, and later budgets, guard policies and replay. The
threat model lists repudiation ("admin changes cannot be attributed") and the
integrity of that record as risks. Application logs are not enough: they are
not tied to an organisation, members cannot read them, and anyone who can
edit them leaves no trace.

The record has to show who did what and when, to the people in the
organisation, and show when it has been changed after the fact.

## Decision

- **One chain per organisation.** Every administrative action appends an
  entry: its sequence number in the organisation's chain, the time
  (microseconds, UTC), the actor (user id and login at the time, or none for
  the command line), the action, the project and subject it concerns, and
  details as a small JSON object of strings. Organisations are the unit of
  membership, so the chain is what one organisation's members can read and
  verify, and appends in one organisation never wait for another.
- **Each entry carries the SHA-256 of the one before.** The first entry's
  previous hash is 32 zero bytes. An entry's hash covers its fields and the
  previous hash, each as a 4-byte big-endian length followed by its UTF-8
  bytes (a missing value is the length `0xFFFFFFFF` alone), in this order:
  `pulse.audit.v1`, organisation id, sequence number, time
  (`yyyy-MM-ddTHH:mm:ss.ffffffZ`), actor id, actor login, action, project
  id, subject, details, previous hash (lowercase hex). The encoding is
  unambiguous and short to reimplement, so anyone can check an exported log.
- **A head per organisation.** `audit_heads` holds the sequence number and
  hash of the latest entry, updated in the same transaction. Appends lock the
  head row, so a chain has no gaps or forks under concurrent changes, and
  deleting the newest entries shows as a mismatch with the head.
- **Written with the change, in the same transaction.** A change that commits
  has its entry; one that rolls back has none.
- **Append-only in the database.** A trigger refuses `UPDATE`, `DELETE` and
  `TRUNCATE` on `audit_entries`, so editing the log takes a deliberate
  `ALTER TABLE` by the table owner, not a stray query or a bug.
- **Verification walks the chain.** `GET /v1/organizations/{id}/audit/verify`
  recomputes every hash in order and reports either "intact" with the number
  of entries and the head hash, or the first broken link: an entry whose
  content no longer matches its hash (`changed`), one that does not point to
  the entry before it (`unlinked`), a gap in the sequence or missing newest
  entries (`missing`), or a head that does not match the last entry
  (`head`). Members can read and verify the log; it shows nothing they cannot
  already see.
- **Recorded actions:** organisation created and renamed; member added, role
  changed and removed (or left); project created and updated; key created and
  revoked, from the dashboard or the command line. Budgets, settings and
  replay join the same log when they exist.

## Consequences

- Someone with full database access can still rewrite the whole chain and its
  head consistently. The chain makes that detectable only against a copy of
  the head hash kept elsewhere, so the dashboard shows the head hash to
  record. Each browser that verifies the chain also keeps the newest hash it
  found intact, and the next check warns if that entry has changed or is gone.
  Signing heads with a key outside the database is a possible later step.
- Changes made before this log existed are not in it; a chain starts at the
  first audited action.
- An organisation with an audit log cannot be deleted until deciding what
  happens to its log; the foreign keys restrict it. No deletion path exists
  today.
- Verifying reads the whole chain. Administrative actions are rare, so this
  stays small; the check streams entries and has a 30-second timeout.
