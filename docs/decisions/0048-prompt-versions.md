# 0048. Model calls carry their prompt's name and version

- **Status:** accepted
- **Date:** 2026-12-18
- **Amends:** [0044](0044-evals.md) (results compared per model and per day only)

## Context

A team changes a prompt and wants to know whether the change helped. Did the
new version cost less per call, answer faster, fail less often, and pass the
project's evals more often than the old one? Pulse can answer those questions
per model and per day. It cannot answer them per prompt, because a span does
not say which prompt produced it. Decision 0044 left this open: "Comparing
prompt versions waits for spans to carry one."

The prompt's text is not enough to tell versions apart. Apps fill templates
with the user's words, and Privacy Shield masks parts of the text before it
leaves the app. Only the app knows which template, and which version of it,
it used. So the app has to say so.

OpenTelemetry's GenAI conventions name the two attributes for this:
`gen_ai.prompt.name` ("the name of the prompt that uniquely identifies it",
such as `analyze-code`) and `gen_ai.prompt.version` (any scheme: `1.0.0`,
`2025-05-01`, `prod`, `v2`). Both are still in development there. Pulse
already reads the GenAI names for tokens and cache usage
([decision 0042](0042-prompt-cache-pricing.md)).

## Decision

- **The attributes are OpenTelemetry's.** A span says which prompt it ran with
  `gen_ai.prompt.name` and `gen_ai.prompt.version`. An app instrumented with
  OpenTelemetry can set them itself and send them over OTLP; Pulse's SDKs set
  them for it.
- **What counts:**
  - The name is a string of 1 to 128 characters with no control characters,
    trimmed.
  - The version is such a string of up to 64 characters, or a whole number,
    which is stored as its digits.
  - A name without a version is a prompt with no version. A version without a
    name means nothing.
  - Anything else is ignored, not rejected: the span is valid either way, as
    for Privacy Shield counts ([decision 0025](0025-privacy-shield-rollups.md)).
- **The SDKs set them on model calls made inside a prompt block:**
  - Python: `with pulse.prompt("answer_ticket", version="4"):`, which also
    works as `async with` and as a decorator.
  - TypeScript: `pulse.prompt({ name, version }, () => …)`.
  - .NET: `using (PulseSdk.Prompt("answer_ticket", "4")) { … }`.

  The block is kept in the same context as the current span, so it follows
  `await` and threads the way spans do. The innermost block wins. Only
  model-call spans (`kind: "llm"`) get the attributes; the steps around them do
  not, so a trace says which call used which prompt. An app that builds its own
  spans can set the attributes on them directly.
- **Stored as columns:**
  - `spans.prompt_name` and `spans.prompt_version`, written by the worker from
    the attributes, like the cache columns. They come with a partial index on
    the spans that have a prompt, for the traces filter.
  - `eval_results` gets the same two columns. A verdict keeps the prompt of the
    call it graded, from rule checks, judges and "Check recent calls" alike.
- **A rollup per hour:**
  - The table: `prompt_rollups_hour (project_id, bucket, prompt_name,
    prompt_version, model, calls, priced_calls, errors, input_tokens,
    output_tokens, cost_usd, duration_ms_sum, latency_histogram)`.
  - It counts model calls with a prompt, from the rows a batch actually
    inserted, in the same transaction. A redelivered batch adds nothing.
  - "No version" and "no model" are stored as empty strings, because they are
    part of the key.
  - `priced_calls` counts the calls that had a price, so cost per call stays
    right when a version ran partly on a model Pulse cannot price.
  - It keeps the same log-bucketed latency histogram as `rollups_minute`.
    Percentiles are computed when read, so p95 can be compared across versions
    and days.
  - Hours are enough: the page compares versions over days.
- **The API:**
  - Members can list the prompts seen in a window, each with its versions: calls,
    error rate, cost per call, tokens per call, p50 and p95 latency, the models
    it ran on, and when it was first and last seen.
  - For one prompt, the API also returns a series per day for each version,
    and each evaluator's pass rate per version from `eval_results`.
  - The traces list can be filtered to the traces where a model call used a
    prompt, or one of its versions.
  - A span's details include its prompt.
- **The dashboard:**
  - A Prompts page, after Models, sets a prompt's versions side by side, with
    the day-by-day series and the pass rates.
  - Each version links to its calls in the traces list. A model call's panel
    names its prompt.
  - The demo's support assistant rolls out a new version of its answer prompt
    during the week, so the page has a change to show.

## Consequences

- Comparing versions needs one line in the app per prompt. Calls made outside a
  prompt block, and spans from older SDKs, have no prompt. They still count in
  every other view.
- The names are labels from code, like span names, and they are stored and
  shown as sent. They should not hold users' data; the SDK docs say so.
- A version that changes on every call, such as a hash of the filled-in text,
  would add a rollup row per call and hour. The docs say a version names a
  template, not a request. The API returns at most 50 prompts and their 20 most
  recent versions, so the page stays readable either way.
- Like the other rollups, the rows are not dropped with the spans' retention
  partitions. They are deleted with the project.
- Spans and verdicts stored before this change have no prompt. They are not
  backfilled.
- Ask Pulse, alerts and budgets do not take a prompt yet. Each can be added
  later from the same columns.

## Notes

### 2026-12-20: the API and the dashboard, as built

- **Series by the hour, six hours or day.** One prompt's versions come with a
  series per version at a step of `1h`, `6h` or `1d`. By default it is the
  finest step that keeps the window at 200 points or fewer, as for Privacy
  Shield counts. A window counts the hours that start inside it, so the page
  starts its window on a whole hour.
- **Which versions.** The list holds the 50 most used prompts of the window,
  each with its 20 most recently used versions. One prompt's series and pass
  rates cover the same 20.
- **The comparison.** The page puts the newest version against the one before
  it in a sentence: cost per call, median latency, errors, and each evaluator
  whose pass rate moved. It compares two versions only once each has made 20
  calls, and a pass rate only with 20 checks on both; below that, rates show
  mostly noise. A judge that grades a sample often has fewer, so its cells say
  how many checks they hold.
- **Side by side.** The versions are columns, newest first, and each value
  shows its change from the version to its right. The change is never
  coloured as good or bad: cheaper or shorter is not always better. The
  charts follow the four most recently used versions.
- **A version's traces.** The traces list and the export take `prompt` and
  `promptVersion`, and the API refuses a version without its prompt. Calls
  made without a version cannot be picked out on their own, so their column
  has no link.
- **The demo.** `support_reply` ships a new version every Tuesday at
  14:00 UTC, to a growing share of traces over six hours. Even versions ask
  for replies under 160 characters: about the same cost per call, answers
  that come sooner and all pass the length rule, and a billing reply the judge
  finds curt.
