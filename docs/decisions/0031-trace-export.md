# 0031. Exporting traces as JSON Lines

- **Status:** accepted
- **Date:** 2026-12-07

## Context

Teams need their traces outside Pulse: to analyse them in a notebook, build an
evaluation set from real prompts, keep them past the retention period, or move
to another tool. Retention already removes old data on schedule (decision
0008); nothing yet takes data out. An export can hold every prompt of a project
for a quarter, so it is both a large read and a sensitive one.

## Decision

- **`GET /v1/projects/{id}/export`, one trace per line.** The body is JSON
  Lines (`application/x-ndjson`), oldest trace first. Each line is a trace with
  its totals and metadata and its spans nested in start order, with ids, times,
  model, tokens, cost, attributes and, unless `content=false`, input and
  output. One trace per line keeps a trace whole, and JSON Lines reads in jq,
  DuckDB, pandas or a few lines of any language. It is a download
  (`Content-Disposition: attachment`) with a filename naming the project and
  the window.
- **The traces filters.** The export takes the same parameters as the traces
  list (window, status, provider, model, user, session, name, tags, duration
  and cost), so the dashboard can export exactly the list on screen. The window
  is at most 92 days, like every trace query.
- **Streamed, and bounded.** Rows are read from PostgreSQL and written to the
  response as they arrive, so the API holds one trace at a time whatever the
  export's size. One request writes at most 10,000 traces; if more match, its
  last line is `{"next": "<cursor>"}`, and passing it as `cursor` continues
  where it stopped. The query has a five-minute timeout.
- **Any member, from the dashboard, a few times a minute.** Members can read
  every trace in the dashboard already, so exporting is not owner-only. A
  download is a plain `GET`, which another site could start with the visitor's
  cookie; it could not read the file, but a request whose `Sec-Fetch-Site` is
  `same-site` or `cross-site` is refused (`403 export_cross_site`) all the
  same. Each user may start 3 exports a minute (a Redis token bucket).
- **Every export is in the audit log.** The audit log records administrative
  changes (decision 0024); taking a project's data out is as important to know
  about, so each export appends `data.exported` with the window, the filters,
  whether content was included, and whether it continued an earlier export.
  The entry is written before the file starts, so an export that fails part-way
  is still on record.
- **Errors after the first byte end the file.** Once streaming has begun the
  status can no longer change; a failure closes the connection, and the file
  ends without its last newline.

## Consequences

- An owner who must keep content inside Pulse can see who exported what; the
  dashboard's member/owner roles do not narrow exports further.
- A trace whose spans arrived more than two days apart is stored as two rows
  (decision 0008) and appears on two lines with the same `traceId`.
- Deleting data on request (as opposed to letting retention drop it) is still
  to come.
