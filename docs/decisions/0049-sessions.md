# 0049. Sessions: a conversation's traces read as one

- **Status:** accepted
- **Date:** 2026-12-21

## Context

A chat, or any task that takes several requests, is several traces. The SDKs
and OTLP already let an app name the session a trace belongs to
(`sessionRef`, `session.id` or `gen_ai.conversation.id`), and the worker
stores it on the trace. The dashboard barely uses it: a trace shows its
session, and the traces list can be filtered to one.

That leaves two questions without an answer:

- Which conversations went wrong, ran long or cost the most? Traces are listed
  one by one, so a conversation of twelve cheap traces never stands out.
- What was said? To read a conversation, someone opens each of its traces and
  looks for the model call that holds the user's words.

## Decision

- **A session is the traces of a project that share a `session_ref`.** There is
  no sessions table. A session has no start or end event, so a row for it
  would only repeat what its traces say and would have to be kept in step with
  them. It is grouped when read, and it expires with its traces.
- **One index:** `traces (project_id, session_ref, started_at)` where
  `session_ref` is not null. It finds one session's traces in every partition
  without scanning them, and serves the traces list's `session` filter too.
- **The list** (`GET /v1/projects/{id}/sessions`):
  - It groups the traces that started in a window, 24 hours by default, so a
    session's numbers are those of the window. Each session has its traces and
    how many failed, its first start and last end, tokens, cost, and the user
    of its latest trace that names one.
  - It is ordered by the latest activity a page at a time, or it is the top of
    the window by traces (`busiest`) or by cost (`costliest`), as the traces
    list is ([decision 0023](0023-ask-pulse-typed-queries.md)).
  - It can be narrowed to one user, and to sessions with a failed trace
    (`status=error`) or without one (`status=ok`).
- **The totals** (`GET /v1/projects/{id}/sessions/summary`) take the same
  filters: sessions, how many had a failure, their traces, tokens and cost.
- **One session** (`GET /v1/projects/{id}/sessions/turns?session=`):
  - It returns the session's totals and its traces, oldest first, 50 at a
    time. A session's name can be any text, so it is a parameter and not part
    of the path.
  - By default it covers the longest retention, so the whole conversation is
    there whatever window the list had.
- **What was said.** Each turn carries `asked` and `answered`, text taken from
  the spans' recorded content:
  - `asked` is the text of the trace's root span input: a string, the last user
    message of a conversation, or the only text value of an object, which is
    what a function with one text argument records. Without one, it is the last
    user message of the trace's first model call.
  - `answered` is the text of the root span's output, or else that of the
    trace's last model call. When that call failed there is no answer: what an
    earlier step returned, such as a classification, is not one.
  - Both are cut to 2,000 characters, and `null` when content was not captured,
    was stored cut short, or holds no text. The trace has the rest.
  - The text is what the worker stored, so whatever Privacy Shield masked stays
    masked. Whoever may open a span may read it: every member of the project's
    organisation.
- **The dashboard:** a Sessions page after Traces lists them. A session opens
  as its conversation, each turn linked to its trace, and a trace's session
  links there.

## Consequences

- An app that never names a session sees an empty page that shows how to.
- Grouping reads every trace of the window that has a session, as the totals of
  the traces list do. On a laptop, the list over 30 days and a million traces
  took 1.2 s, and over one of those days 10 ms. Projects with millions of
  traces a day will want an hourly rollup, and the endpoints can move to one
  without changing.
- An app that uses the same ref for everything, such as the user's id, gets one
  endless session. It is still paged, and the docs say to name a conversation.
- Two apps, or two users, that pick the same ref share a session. Pulse does
  not split them, since only the app knows what it meant.
- The rules for `asked` and `answered` are a guess about how apps record
  content. When they miss, the turn shows no text and still links to its trace.
