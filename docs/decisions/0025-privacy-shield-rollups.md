# 0025. Privacy Shield counts in hourly rollups

- **Status:** accepted
- **Date:** 2026-12-06

## Context

The SDK masks emails, phone numbers, card numbers, IBANs, secrets and JWTs
before anything leaves the app, and counts what it replaced on each span as
`pulse.privacy.<kind>` attributes ([decision 0014](0014-privacy-shield-in-the-sdk.md)).
The Privacy Shield page has to show what was masked, by kind and over time,
without ever showing an original value.

Counting from the spans when the page opens would read the `attributes` of
every span in the window, across partitions, for up to 92 days. The Models page
had the same problem and reads per-minute rollups instead.

## Decision

- **Hourly rollups:** `privacy_rollups_hour (project_id, bucket, kind,
  span_name, masked, spans)`. `masked` counts the values the SDK replaced, and
  `spans` counts the spans in which it replaced at least one. The page charts
  days and weeks, so hours are enough. Minute rows for every kind and span name
  would be 60 times larger, and no chart needs them.
- **Written at ingest with the spans.** It happens in the same transaction, from
  the rows that were actually inserted. The insert returns only the span's name
  and its `pulse.privacy.*` attributes, not the rest of them. A redelivered
  batch inserts nothing, so it adds nothing, just as for the trace and model
  rollups ([decision 0008](0008-telemetry-storage-layout.md)).
- **What counts:** an attribute named `pulse.privacy.<kind>`, where the kind
  matches `^[a-z][a-z0-9_]{0,31}$` (the SDK's rule for custom pattern names),
  and its value is a whole number from 1 to 1,000,000. At most 16 kinds count
  per span, in name order. Anything else is ignored, not rejected: the span is
  valid either way, and a malformed count should not lose it.
- **`redact_failed` is a kind like the others.** It counts strings the SDK
  dropped because the app's own `redact` hook raised. The page shows it as a
  warning: privacy failed closed, but the hook needs fixing.
- **By span name, not by trace or user.** Span names say where personal data
  enters the app ("chat.completions", "lookup_order"), and they come from code.
  The rollup keeps no trace id, user, value or placeholder.
- **The page reads only the rollup.** `GET /v1/projects/{id}/metrics/privacy`
  returns the window's total, its kinds (the 64 most masked), a series with the
  8 most masked kinds and a total per bucket, and the 10 span names with the
  most masked values. A bug in the page cannot show a value it was never sent.
  The default window is the last 7 days, and the step is `1h`, `6h` or `1d`.

## Consequences

- The counts are what the SDK reports. An app with a key could send made-up
  counts, but only to its own project, which only its own members can read.
- Spans stored before this rollup existed are not counted. If that matters,
  they can be backfilled once from `spans.attributes`.
- A window counts the hours that start inside it, so a window that begins at
  10:30 leaves out 10:00–10:30.
- Like `rollups_minute`, the rows are not dropped with the spans' retention
  partitions. They hold counts and span names only, and they go when there is
  a way to delete a project's data.
