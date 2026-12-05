# 0023. Ask Pulse: a question becomes a typed trace query, never SQL

- **Status:** accepted
- **Date:** 2026-12-05

## Context

Ask Pulse (Milestone 5) answers questions about traces in plain words, such
as "slowest Gemini calls from yesterday that failed" or "what did user 42 cost
this week", from a command bar. Two risks shape it. A question turned into SQL
by a model is an injection path, and prompt injection can come from the
question itself. And trace content (prompts and outputs) is the most
sensitive data Pulse holds, so it must never be sent to a model. Ask Pulse
must also work without any model key, including in the static demo.

The traces API already takes a typed filter (decision 0017), but it could
not answer these questions: it had no "slowest" or "most expensive" order, no
duration or cost threshold, and no totals.

## Decision

- **A small typed query, not SQL.** An Ask Pulse query is JSON with a fixed
  set of fields: a time window, `status`, `provider`, `model`, `user`,
  `session`, `tags`, `name`, `minDurationMs`, `minCostUsd`, `sort` (`newest`,
  `slowest` or `costliest`) and the answer wanted (`list` or `total`). Each
  field is a parameter of the traces API, so a query runs through the same
  parameterised query layer as the Traces page. No part of it becomes SQL
  text.
- **The traces API carries the new fields.** It gains `minDurationMs`,
  `minCostUsd` and `sort`, and `GET /v1/projects/{id}/traces/summary` returns
  totals (traces, failures, tokens, cost, median and p95 duration) for the
  same filters. Sort orders are fixed SQL fragments chosen from an enum.
  Sorted lists are the top 100 of their window, without further pages: that
  answers "slowest" and "costliest", and paging a sorted list would need a
  cursor per order.
- **Validated on both sides.** The dashboard checks a query against the
  schema and the allow-list of fields and values before showing it; the API
  validates every parameter as it always has. Unknown fields or values are
  rejected, never ignored.
- **Chips before results.** The parsed query is shown as chips, which can be
  removed or edited before it runs, and it lives in the URL, so an answer can
  be shared and its filters checked.
- **Rule-based first, a model optional.** A deterministic parser in the
  dashboard handles common phrasings (time ranges, failures, provider and
  model names, "slowest", "most expensive", "over 2 s", "over $0.05",
  user, session and tag) with no key, so it also runs in the static demo.
  Words it did not use are shown, so nothing is silently dropped. A
  model-backed parser can come later on the server: it would receive only the
  question and the list of fields and allowed values, never trace content,
  and its JSON would pass the same validation.
- **Asked from two places.** The Ask page has a question box, the chips
  with selects for the answer, order and window, and the answer: a trace
  list, or totals with a "List these traces" button. The ⌘K command bar
  reads a question as it is typed and shows its chips under it; Enter opens
  the Ask page with that query.

## Consequences

- Ask Pulse can only ask what the traces API can answer. A new kind of
  question needs a typed field first, which keeps the query layer the single
  place that touches SQL.
- Answers are about traces: "Gemini calls that failed" are failed traces with
  a Gemini call. Per-call figures stay on the Models page.
- A sorted list or a total reads every trace in its window. Both are bounded
  by the 92-day window, storage-day pruning and the 15-second command timeout.
