# 0051. User feedback: what people thought of an answer

- **Status:** accepted
- **Date:** 2026-12-22

## Context

Pulse knows what an answer cost, how long it took, whether it failed and what
the project's evals say about it. It does not know whether it helped the
person who asked. Many apps already show a thumbs up and a thumbs down under
an answer, and the click ends up in the app's own database, away from the
prompt, the model and the trace that produced the answer.

With the click on the trace, three questions get an answer:

- Which answers did people dislike, and what did they say was wrong?
- Did the new version of a prompt help people more than the old one?
- Is it getting better or worse?

## Decision

- **Feedback belongs to a trace.** A trace is one request to the app, which is
  what a person rates. It has at most one feedback, and sending another
  replaces it, so a retry changes nothing and a person can change their mind.
- **A rating is `up` or `down`, with an optional comment.** Two values keep
  every number simple: the share of ratings that are up. An app with stars
  decides which of them mean "helped" and which "did not", as satisfaction
  surveys do, and leaves out the middle. `none` takes feedback back, with its
  comment.
- **The app sends it through its server**, with the project's API key:

  ```
  POST /v1/feedback
  {"traceId": "4bf9…", "rating": "down", "comment": "It answered another question."}
  ```

  The key can write traces, so it must not be in a web page or a mobile app.
  The app hands the trace's id to its page with the answer, and gets it back
  with the click.
- **The API stores it directly**, unlike spans. Spans arrive by the thousand
  and go through the stream; feedback comes at the pace of people clicking.
  Writing it at once needs no new kind of stream entry, which workers of an
  older version could not read, and the app learns whether it was stored.
  Requests are limited like ingest, in buckets of their own.
- **It does not wait for its trace.** SDKs send spans in batches, so a quick
  click can arrive before the trace it is about. Feedback for a trace Pulse
  has not seen is stored, and shows once the trace is there.
- **Stored as one small table**, `trace_feedback (project_id, trace_id,
  retention_days, day, rating, comment, rated_at)`:
  - Its key is the project and the trace. It is not partitioned: there is at
    most one row per rated trace, a small part of the traces.
  - `day` and `retention_days` are those the trace is stored under
    ([decision 0008](0008-telemetry-storage-layout.md)): from the trace's
    assignment in Redis, else from its stored row, and for a trace nobody has
    seen, a new assignment that the trace then gets too. They lead from
    feedback to the trace's partition, and say when it expires: the hourly
    maintenance deletes feedback with the traces of its day.
  - Deleting a project deletes its feedback with its other rows.
- **A comment is content.** It is up to 2,000 characters; the rest is cut. The
  SDKs run Privacy Shield over it before it leaves the app, and leave it out
  when content capture is off. The rating is sent either way.
- **The SDKs** get two calls each:

  | | The current trace's id | Sending feedback |
  |---|---|---|
  | Python | `pulse.current_trace_id()` | `pulse.feedback(trace_id, "up", comment=…)` |
  | TypeScript | `currentTraceId()` | `feedback(traceId, "up", { comment })` |
  | .NET | `PulseSdk.CurrentTraceId` | `PulseSdk.Feedback(traceId, FeedbackRating.Up, comment)` |

  The id is empty outside a trace and in one that is not recorded (sampled out,
  or Pulse is off), and feedback without an id does nothing. Feedback goes
  through the SDK's background sender, in turn with the batches of spans and
  with the same retries, so neither holds up the other; it never blocks or
  raises.
- **Where it shows:**
  - A trace, in lists, in detail, in a session's turns and in the export,
    carries `feedback`: its rating, comment and time.
  - The traces list, the totals, the export and Ask Pulse take `feedback`:
    `up`, `down`, `any` or `comment`. An export without content leaves comments
    out too.
  - A session says how many of its traces were rated up and down.
  - One prompt's versions come with the ratings of the traces that used each.
    A trace that used two versions counts for both.
  - `GET /v1/projects/{id}/metrics/feedback` has the totals and a series per
    hour, six hours or day. As for evals, a rating counts at the time of the
    answer, not of the click, so a change to the app shows where it happened.
- **The dashboard** shows the share of helpful answers over time and the latest
  comments on the Evals page, which is where a team looks at quality.

## Consequences

- An app needs three small changes: hand out the trace's id, take the click,
  and call `feedback`. Apps that send OpenTelemetry can post to `/v1/feedback`
  with the same trace id their exporter sends.
- People who are unhappy rate more often than people who are not. The share of
  helpful answers says how things change and which version does better, not how
  many users are happy. The dashboard always shows the number of ratings next
  to a share, and compares two versions only when each has at least 20. It says
  "more often" or "less often" only when the gap is wider than chance would
  usually make it (1.96 standard errors of the difference), and "about as often"
  otherwise.
- Feedback for a mistyped trace id is accepted and never shows. Refusing it
  would refuse quick clicks as well.
- Several people rating one trace, as in a group chat, replace each other's
  rating. Feedback per person can come later with a longer key.
- Counting ratings joins feedback to traces when it is read. Rated traces are
  few; a project with very many can get an hourly rollup later, as prompts have.
- Alerts do not watch ratings yet.
