# 0055. Errors: the same failure counted once

- **Status:** accepted
- **Date:** 2026-12-28

## Context

Pulse shows failures one at a time: a red trace in the list, a failed step in
its waterfall. During an incident that is a wall of red. Five hundred failed
traces can be one rate limit, or one rate limit and three bugs, and nothing
says which. It takes reading them to see how many different errors there are,
which of them is new since yesterday's deploy, and whom it hurts.

## Decision

- **An error is a fingerprint.** Two failed spans are the same error when they
  are the same step (its kind and name) with the same message, once the parts
  of the message that vary are taken out: ids, amounts, dates, addresses, and
  the values Privacy Shield masked. HTTP status codes and the short numbers in
  names such as `gpt-4.1` stay, because they tell errors apart. Only the first
  line of a message counts.
- **Computed once, when the span is stored.** The worker writes it to
  `spans.error_fingerprint`. Working it out when read would run the same text
  processing over every failed span each time the page opens. It is code rather
  than SQL so that it can be tested case by case.
- **A failure is counted where it started.** An exception on its way up marks
  every step around it as failed, so one timeout inside an agent is three
  failed spans. A failed span with a failed child is left out of the counts.
  This is decided when read, because a child can arrive after its parent.
- **No table of errors.** The groups are formed when read, as sessions and
  users are ([decisions 0049](0049-sessions.md) and [0052](0052-users.md)), and
  expire with their traces. A partial index holds the failed spans alone, so a
  project pays for it only when something fails.
- **New means not seen before the window.** An error's first time is looked up
  over everything the project keeps. When the window reaches back as far as
  that, nothing older is left to compare with, and `isNew` is `null` instead of
  a guess.
- **The list** (`GET /v1/projects/{id}/errors`) has the top of a window by
  count (`frequent`, the default), by first time (`newest`) or by last time
  (`recent`), with totals and a series for the chart. Each error has its
  traces, the users it reached, the models involved, and its spread over 24
  equal parts of the window. It can be narrowed to a kind of step or a model.
- **One error** (`GET /v1/projects/{id}/errors/{errorId}`) adds the 50 latest
  times it happened, each a link to its trace.

## Consequences

- On a laptop, with 1.8 million spans over 90 days of which 90,000 failed, the
  query that finds the errors takes 30 ms for one day and 150 ms for thirty.
- Errors are grouped from the upgrade on. Spans stored earlier have no
  fingerprint, so on the first day even an old error looks new.
- The same message from two steps is two errors. They can have two causes, and
  they are fixed in two places.
- Changing how a message is read splits every error into one before and one
  after the change. A test pins one fingerprint so that it cannot happen
  unnoticed.
- There is no "resolved" state. An error that is fixed stops appearing, and
  Pulse does not need to be told.
