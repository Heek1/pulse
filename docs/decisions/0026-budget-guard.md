# 0026. Budget Guard: budgets, a forecast cone and a guard state the SDK acts on

- **Status:** accepted
- **Date:** 2026-12-06

## Context

Model spend can run away within an hour: a retry loop, a prompt that grew, a
new feature on an expensive model. Charts show it afterwards. Budget Guard is
meant to act before the money is gone. A project sets a monthly and a daily
budget. Pulse forecasts where each period will end, and the SDK applies the
policy the owner chose: warn, switch to a cheaper model, or stop calling.

Three constraints shape it:

- The SDK must never slow the app down or take it offline because Pulse is
  slow or unreachable.
- The ingest path never reads PostgreSQL (decision 0010), and the guard
  endpoint is called by every app process, so it should not either.
- Whatever the guard does to a call has to be visible on that call's trace.

## Decision

- **One budget per project** in `budgets (project_id, monthly_usd, daily_usd,
  policy, downgrades, updated_at)`. At least one limit is set, each from $0.01
  to $1,000,000. Periods are UTC calendar months and UTC days, the same days
  as every chart.
- **Policies:**
  - `warn`: the SDK logs a warning and marks the span.
  - `downgrade`: the SDK swaps the model for a configured cheaper one of the
    same provider (at most 20 pairs, such as `openai/gpt-4.1 →
    openai/gpt-4.1-mini`). A model with no pair is only warned about.
  - `block`: the SDK raises `BudgetExceeded` before calling the provider.

  A policy acts only once a period's spend has reached its limit. Before
  that, the guard only reports.
- **Spend** is the sum of `rollups_minute.cost_usd` since the start of the
  period. The worker writes it at ingest, so it trails the calls by seconds.
- **Forecast**, computed in `Pulse.Core` from history only, with no model to
  train:
  - The day takes the mean cost of each remaining hour of the day over the
    last 7 days, so it follows the app's daily rhythm.
  - The month takes the mean and spread of the last 14 full days and spreads
    them over the remaining days.
  - The cone runs from the 10th to the 90th percentile (±1.2816 σ, with the
    spread growing with the square root of the time left), and never below
    what has already been spent.
  - Days before the project's first call are left out instead of counting as
    days that cost nothing, so a new project is not forecast as cheap. A
    project with no history gets a cone of zero width at its current spend.
- **State** per period:
  - `exceeded`: spend has reached the limit.
  - `nearing`: spend is at 80% or more, or the middle of the forecast is over
    the limit.
  - `ok`: anything else.

  The guard state is the worse of the two periods, together with the period
  that set it.
- **Where it is computed:**
  - The worker evaluates every project with a budget every 30 seconds. It
    writes the guard state to Redis (`pulse:guard:<project>`), and the entry
    expires after two minutes.
  - Saving a budget evaluates it at once, and removing one deletes the
    entry, so a change applies within the SDK's next refresh.
  - `GET /v1/guard` (API key) reads only Redis. With no entry it answers
    `active: false`. That covers "no budget", "not evaluated yet" and "the
    worker is down", and in all three cases the app carries on.
- **The SDK never waits on the guard.** It fetches the state in the
  background every 30 seconds. Until the first answer, and whenever Pulse
  cannot be reached, it fails open. `guard_on_error="closed"` makes an
  unreachable Pulse count as an exceeded budget instead.
- **On the trace:** every call the guard touched carries
  `pulse.guard.action` (`warn`, `downgrade` or `block`), `pulse.guard.reason`
  (`exceeded`, or `unreachable` when an unreachable Pulse counts as exceeded),
  `pulse.guard.period`, and, for a downgrade, `pulse.guard.requested_model`. A blocked call is
  recorded as a failed span with the `BudgetExceeded` message.
- **Audited:** saving or removing a budget appends `budget.updated` or
  `budget.removed` to the organisation's chain (decision 0024), with the
  limits, policy and pairs as they now are.

## Consequences

- The guard reacts within about a minute: up to 30 seconds for the worker to
  re-evaluate, plus up to 30 for the SDK to refresh. A burst can overshoot a
  limit by that much spend. The docs say so. Budget Guard is a brake, not a
  hard quota.
- Costs come from the price list, priced when each span started (decision
  0011). A model without a price
  costs nothing here, so its spend cannot trip a budget.
- Only owners change budgets. Members see them and the forecast.
- An ingest key can now read one thing: its project's guard state, including
  the deciding period's spend and limit. Keys belong on servers anyway.
- The forecast is simple on purpose: it explains itself ("the last 7 days at
  this hour") and it is cheap. Seasonality beyond a day, and the week inside
  a month, are left out.
