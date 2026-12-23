# 0052. Users: what each person's traces add up to

- **Status:** accepted
- **Date:** 2026-12-23

## Context

The SDKs and OTLP already let an app name the person a trace was for
(`userRef`, `enduser.id` or `user.id`), and Pulse stores it on the trace. The
dashboard uses it only as a filter, so someone has to know the user before they
can look.

That leaves the questions a team starts with unanswered:

- Who costs the most? A few people often make most of the bill, and a price
  per seat or a limit per user is a guess until someone knows how much.
- Who had a bad time? Ten failed requests spread over ten people are a blip;
  ten in a row for one person is a support ticket.

## Decision

- **A user is the traces of a project that share a `user_ref`.** As with
  sessions ([decision 0049](0049-sessions.md)), there is no users table: the
  rows are grouped when read and expire with their traces. Pulse knows no name
  and no profile, only the ref the app sent.
- **The list** (`GET /v1/projects/{id}/users`):
  - It groups the traces that started in a window, 24 hours by default. Each
    user has their traces and how many failed, their sessions, the first and
    last activity, tokens, cost, and how many answers they rated up and down.
  - It is the top of the window by cost (`costliest`, the default), traces
    (`busiest`) or failed traces (`failing`), or it is ordered by the latest
    activity a page at a time (`recent`). Cost comes first because it is the
    question the list is there for.
  - It can be narrowed to one user, and to users with a failed trace
    (`status=error`) or without one (`status=ok`).
- **The totals** (`GET /v1/projects/{id}/users/summary`) take the same filters:
  users, how many had a failure, their traces, tokens and cost, the cost of the
  costliest tenth of them, and the traces that name no user. The last two keep
  the page honest: one says how uneven the bill is, the other how much of the
  traffic the list leaves out.
- **No new index.** Sessions have one on their ref, so the same was tried here
  over 30 days, a million traces and 20,000 users on a laptop. One user's traces
  came back in 4 ms instead of 80, but PostgreSQL then read the list through the
  index as well, which took 2.5 s instead of 1.4. The list is the page people
  open, 80 ms is quick enough, and every index slows ingest.
- **The dashboard:** a Users page after Sessions. A user's row opens their
  traces in the same window, and their session count opens their sessions.
  There is no page for a single user: those two lists already show everything
  Pulse knows about one.

## Consequences

- An app that never names a user sees an empty page that shows how to.
- `user_ref` is personal data when the app makes it so. The docs already ask for
  an internal id instead of an email address, Privacy Shield masks an email
  address sent as one, and masking gives the same person the same placeholder,
  so they still count as one user.
- Grouping reads every trace of the window that names a user: 1.4 s for the 30
  days above, 70 ms for one of them. As for sessions, projects with millions of
  traces a day will want a rollup, and the endpoints can move to one without
  changing.
- `failing` sorts by the number of failed traces, not by their share. A share
  puts everyone whose only request failed at the top.
