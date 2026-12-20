# 0044. Evals: rule checks and model-graded checks on model calls

- **Status:** accepted
- **Date:** 2026-12-12

## Context

Pulse shows what each model call cost, how long it took and whether it failed.
It does not show whether the answer was any good. Teams ask the same few
questions of their replies again and again:

- Did it mention something it must not?
- Is it valid JSON when the code downstream needs JSON?
- Did it stay short enough?
- For fuzzier qualities ("does it answer the customer's question, politely?"),
  what does a careful reader think?

They want the answer per model and per day, so a model swap is judged on
quality as well as cost.

## Decision

### Evaluators

- **A project's evaluators.** Owners add, change and remove them; members see
  them and their results. A project has at most 20.
- **They check model calls.** Each evaluator looks at `llm` spans. It can be
  narrowed to one span name, to one model, or to both.
- **The reply is what is checked.** The reply text is read the way Replay
  reads it (`ReplayPrompts.OutputText`). A call stored without its reply
  (content capture off, or the reply cut short at 32 KiB) is not checked, and
  it is not counted as a pass or a fail.
- **Pass or fail, with a reason.** Every result is a pass or a fail, with a
  short reason. Pulse writes the reason for a rule; the judge writes it for a
  model-graded check. A pass rate means the same thing for every evaluator, so
  it can be compared across models and days. Pulse does not average scores
  from different scales.

### Rule checks

Rule checks are deterministic and free, and run on every matching call:

| Rule | Passes when the reply |
|---|---|
| `contains` | contains the text, ignoring case |
| `not_contains` | does not contain the text, ignoring case |
| `matches` | matches the regular expression, ignoring case |
| `json` | is a JSON object or array, with or without a Markdown code fence |
| `max_length` | is at most this many characters long |

- **Limits.** Texts are 1 to 200 characters, patterns at most 300 characters,
  and lengths 1 to 100,000 characters.
- **Patterns run on .NET's non-backtracking engine.** Matching then takes time
  in proportion to the reply's length, so no pattern can hang the worker. A
  pattern that does not compile is refused when the evaluator is saved.
- **Checked as the spans are stored.** When the worker stores a batch, the same
  transaction checks the calls it inserted against their project's enabled
  rules and writes the results. Storing a batch twice inserts no span twice,
  so it checks nothing twice. The worker reads evaluators from a cache it
  refreshes every 30 seconds, so a change applies within half a minute.
- **A check never costs a batch.** A check that fails is logged and its result
  dropped. Results that cannot be written are dropped behind a savepoint. The
  spans are stored either way.

### Model-graded checks

These are built in a second step, but decided now so the tables fit them.

- **A criterion and a judge model.** The owner writes the criterion in plain
  words and picks `openai` or `anthropic` and a model. The project's provider
  key for that provider (decision 0035) pays for the calls; without one, the
  evaluator cannot be saved.
- **A sample, capped per day.** The judge grades a sample of matching calls:
  1 to 100 %, 10 % by default. It grades at most a daily number of calls, 200
  by default. Sampling is decided by the span and the evaluator, so retrying
  a batch samples the same calls.
- **Queued, then graded by the worker.** The writer queues sampled calls in the
  same transaction that stores them. A worker loop takes queued calls with
  `FOR UPDATE SKIP LOCKED` and a lease, then grades them through the fenced
  client and failure kinds Replay uses: no proxy, no redirects, fixed
  endpoints and bounded time.
- **What the judge sees.** Pulse's fixed instructions are the system prompt.
  Then come the criterion, the conversation as Replay reads it (text only),
  and the reply.
- **What the judge answers.** It must answer
  `{"verdict":"pass"|"fail","reason":"…"}`. Any other answer is an unreadable
  grading, not a fail.
- **Retries.** A rate limit, a timeout or an outage is retried up to 3 times.
  A rejected key or a refused request is shown on the evaluator as its last
  error, and that queued call is dropped.
- **Not spans, not cost.** Like a replay, a grading call is not recorded as a
  span and does not count towards cost, budgets or alerts. Its tokens and cost
  are shown on the evaluator.
- **Content leaves Pulse only by an owner's choice.** It goes to the provider
  the owner picked, with the owner's key. Nothing is graded until an owner adds
  a judge.

### Recent calls, previews, retention

- **A preview before saving.** The form checks a rule against the 20 most
  recent matching calls and shows each pass or fail, storing nothing. Members
  may preview too: they can already read those calls.
- **Checking recent calls.** An owner can check up to 500 matching calls from
  the last 7 days with a new or changed rule. The API checks them itself and
  stores the results.
- **Kept like the spans.** A result carries its span's day and retention and is
  deleted when the span would be. Removing an evaluator, or deleting the
  project, removes its results.
- **Audited.** `evaluator.created`, `evaluator.updated`, `evaluator.removed`
  and `evaluator.checked_recent` record the name, kind, rule and filters,
  never a span's content.

## Consequences

- A project sees its pass rate per evaluator, per day and per model, and every
  failing call links to its trace. That is quality next to the cost and
  latency Pulse already shows.
- Rule checks add a little work to the worker's write transaction, and nothing
  for projects without evaluators. They need no queue and no outbound call.
- Model-graded checks spend the project's own provider credits, within limits
  the owner sets.
- Comparing prompt versions waits for spans to carry one. Pulse has no
  attribute for it today, so results are compared per model and per day.

## Notes

### 2026-12-14: grading, as built

- **The queue.** `eval_queue` holds one row per judge and call. The writer
  queues no more than a judge's daily limit leaves: the limit, less the calls
  graded today and the calls already waiting.
- **The limit.** `evaluator_usage` keeps each judge's calls, tokens and cost
  per UTC day. A worker counts a call against the limit in one statement
  before making it (`ON CONFLICT … DO UPDATE … WHERE calls < limit`), so
  workers running side by side cannot go over it. A call that failed without
  an answer gives its slot back.
- **Claims.** A worker claims 4 calls at a time with `FOR UPDATE SKIP LOCKED`
  and grades them at once. The lease is twice the provider timeout, and at
  least 2 minutes. A claim counts as an attempt, so a call that keeps a worker
  from finishing is dropped after 4 claims too.
- **Retries.** A rate limit, a timeout, an outage, no connection or an answer
  that could not be read is tried again after 30 seconds, 2 and 10 minutes,
  then given up.
- **Last error.** One of `key_missing`, `key_unreadable`, `key_rejected`,
  `refused` and `no_verdict`, or a retried failure that was given up:
  `rate_limited`, `provider_error`, `timeout`, `network`, `unreadable`. The
  next verdict clears it.
- **An answer that is not a verdict** stores no result, but its tokens and
  cost count: the provider charged for them.
- **Gone before graded.** A call whose span is gone, or whose judge was turned
  off or removed, is dropped without a call.
- **Saving a judge.** An enabled judge needs the project's key for its
  provider; a turned-off one does not, so an owner can always stop it. A
  judge's kind never changes. Previews and checks of recent calls are for
  rules only: with a judge, both would spend the project's credits at once.

### 2026-12-20: by prompt version

Verdicts now keep the prompt and version of the call they graded, and the
Prompts page shows each evaluator's pass rate per version
([decision 0048](0048-prompt-versions.md)). The last consequence above no
longer holds: results are compared per prompt version as well as per model and
per day.
