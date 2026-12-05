# 0022. Model Swap Simulator: re-price recorded token counts, compare only priced calls

- **Status:** accepted
- **Date:** 2026-12-05

## Context

"What would the last 30 days have cost on another model?" is the first of the
Model Swap features (Milestone 5). It must work offline, without provider
keys, from what Pulse already stores: every model call's provider, model,
token counts and recorded cost, and per-minute rollups with latency
histograms (decisions 0008, 0011, 0017). The answer is wanted per day, per
feature and per user, with the savings or extra cost, plus an idea of how
fast the other model would be.

Three questions shape the design: which price the other model gets, what to
do with calls whose cost Pulse does not know, and where the latency estimate
comes from.

## Decision

- **Re-price token counts, not traces.** For every model call in the window,
  the simulated cost is its recorded input and output tokens at the target
  model's price. Pricing is linear, so the reader sums tokens per group and
  the API multiplies once per group, with `ModelPricePoint.CostOf`, the same
  arithmetic ingest uses.
- **The target's price today.** The question is what this traffic would cost
  if it moved now, so the target is priced at its current list price, while
  the recorded side keeps the price that was in force when each call ran.
  `GET /v1/prices` lists the models Pulse can price, so the dashboard offers
  only targets that can be simulated. The target is matched like ingest
  matches models (case, `models/` prefix, date suffix), and the response
  names the canonical model.
- **Only priced calls are compared.** A call to a model missing from the
  price table has no recorded cost. Counting its simulated cost would
  overstate the extra cost, and dropping it silently would hide traffic. Such
  calls are left out of both sides and reported in `unpricedCalls`, overall
  and per source model.
- **Days, features and users in one pass.** One query over the window's
  `llm` spans, joined to their traces for the feature (the trace name) and
  the user, groups with `GROUPING SETS`: per UTC day, per feature and per
  user, each per source model. Days are all listed. Features and users are
  the 10 costliest; calls without a user are not shown as one.
- **Everything, or one source model.** Without a source, every model call
  moves to the target. With `sourceProvider` and `sourceModel`, only that
  model's calls do.
- **Latency from the target's own calls.** The estimate is the target
  model's median and p95 in the same project and window, merged from the
  rollup histograms, with the number of calls behind it. If the project
  never called the target, there is no estimate and the dashboard says so.
  Copying another project's or another vendor's numbers would be a guess
  presented as data.
- **In the dashboard,** the Model swap page (under Models) asks the question
  as a sentence: swap every model call, or one model's, for a priced model,
  over 24 hours, 7 days or 30 days. The answer comes first, as the recorded
  and simulated cost on one dot-matrix scale with the difference in words,
  then per day, feature, user and model. The static demo runs the same rules
  in the browser (`web/lib/demo/modelSwap.ts`), with whole days summarised
  once.
- **Bounded cost.** The raw-span pass is limited to 31 days (default 30), is
  pruned to the storage days of the window, and has a 30-second statement
  timeout. Access follows the query API (decision 0017): members read, anyone
  else gets `404`.

## Consequences

- The simulator answers from existing data, with no new tables and no
  provider keys. It is exact for the token counts that were recorded, and it
  says what it cannot price.
- The estimate ignores effects that token counts cannot show: another model
  may need more or fewer tokens for the same task, or answer better or worse.
  Replay (Milestone 6) answers that by running recorded calls on the other
  model.
- Prompt-cache discounts are not modelled on either side (as in ingest).
- A month of raw spans for a very busy project can be slow. If the timeout
  starts to bite, per-day, per-feature and per-user rollups can take over
  without changing the API.
