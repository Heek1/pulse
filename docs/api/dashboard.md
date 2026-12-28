# Dashboard API

The dashboard's own API: sign-in, the signed-in user, organisations, members,
projects, keys, traces and model metrics. Browsers reach it through the
dashboard's origin; it is authenticated by a session cookie, never by an API
key. Design notes: [decision 0015](../decisions/0015-dashboard-sign-in-and-sessions.md).

## Sign-in

| Route | What it does |
|---|---|
| `GET /auth/providers` | `{"github": true}` when GitHub sign-in is configured |
| `GET /auth/github?returnUrl=/traces` | Redirects to GitHub (authorization code + PKCE, no scopes) |
| `GET /auth/github/callback` | GitHub returns here; on success the session cookie is set and the browser goes to `returnUrl` |
| `GET /auth/csrf` | `{"token": "…"}` for the `X-CSRF-Token` header |
| `POST /auth/sign-out` | Ends the session (`204`) |
| `GET /v1/me` | The signed-in user, their organisations (with role) and projects |

`returnUrl` must be a path on the dashboard (`/traces?model=gpt-4.1`); anything
else — absolute or protocol-relative URLs, backslashes, control characters —
is replaced by `/`. A failed sign-in redirects to `/sign-in?error=<code>`:

| `error` | Meaning |
|---|---|
| `access_denied` | The user cancelled on GitHub |
| `not_allowed` | The login is not in `Pulse:Auth:AllowedLogins` |
| `github_unavailable` | GitHub did not answer the profile request |
| `github_profile_invalid` | GitHub's profile could not be used |
| `sign_in_failed` | Anything else, such as an expired or forged `state` |

The first sign-in creates a personal organisation named after the GitHub login,
with the user as owner and one project, `default`.

```json
GET /v1/me
{
  "user": { "id": "0193…", "login": "octocat", "name": "The Octocat", "avatarUrl": "https://avatars.githubusercontent.com/u/583231" },
  "organizations": [{
    "id": "0193…", "name": "octocat", "role": "owner",
    "projects": [{ "id": "0193…", "name": "Default", "slug": "default", "retentionDays": 30 }]
  }]
}
```

## Organisations, projects and keys

Members of an organisation read; owners change things ([decision 0016](../decisions/0016-organisations-roles-and-management-api.md)).
Anything outside the user's organisations answers `404 not_found`, exactly
like an id that does not exist.

| Route | Who | What it does |
|---|---|---|
| `POST /v1/organizations` `{"name"}` | anyone signed in | Creates an organisation; the creator owns it (`201`) |
| `PATCH /v1/organizations/{id}` `{"name"}` | owner | Renames it |
| `GET /v1/organizations/{id}/members` | member | Members, owners first |
| `POST /v1/organizations/{id}/members` `{"login", "role"?}` | owner | Adds someone who has signed in to Pulse once; `role` is `member` (default) or `owner` |
| `PATCH /v1/organizations/{id}/members/{userId}` `{"role"}` | owner | Changes a role |
| `DELETE /v1/organizations/{id}/members/{userId}` | owner, or the member themself | Removes a member, or leaves (`204`) |
| `GET /v1/organizations/{id}/projects` | member | Projects |
| `POST /v1/organizations/{id}/projects` `{"name", "slug"?, "retentionDays"?}` | owner | Creates a project (`201`); the slug comes from the name unless given |
| `GET /v1/projects/{id}` | member | One project |
| `PATCH /v1/projects/{id}` `{"name"?, "retentionDays"?}` | owner | Renames it or changes retention (new traces only); the slug never changes |
| `DELETE /v1/projects/{id}?confirm={slug}` | owner | Deletes the project and all of its data (`204`); see below |
| `GET /v1/projects/{id}/keys` | member | The 100 newest keys: id, name, prefix, `createdAt`, `lastUsedAt`, `revokedAt` |
| `POST /v1/projects/{id}/keys` `{"name"}` | owner | Creates a key (`201`); the response holds the full `key` — **the only time it is shown** |
| `DELETE /v1/projects/{id}/keys/{keyId}` | owner | Revokes it (`204`, idempotent); ingest refuses it at once |

```json
POST /v1/projects/0193…/keys   {"name": "production"}
201 {"id": "0193…", "name": "production", "prefix": "q7hm2xb4ka", "key": "pk_q7hm2xb4ka_…"}
```

Rules: names are 1–100 characters without control characters; slugs are 1–64
lowercase letters, digits or dashes; `retentionDays` is 1, 7, 30 or 90. Limits:
20 organisations per user, 100 members per organisation, 50 projects per
organisation, 20 active keys per project, request bodies up to 16 KiB (`413`
above that). An organisation always keeps at least one owner.

Deleting a project cannot be undone. `confirm` must be the project's slug
(`400 validation_failed` otherwise), so a stray request deletes nothing. In
one transaction the project, its keys, budget, alert rules (with their events
and deliveries) and provider keys go, and the audit log records
`project.deleted`; its keys stop working on every API instance at once, and
spans of the project still on their way are dropped. Its traces, spans and
rollups are then removed by the workers in batches, usually within minutes;
until then they are unreachable, since every query needs the project. The
audit log keeps its entries, because it belongs to the organisation
([decision 0037](../decisions/0037-project-deletion-and-instant-key-revocation.md)).
Export the data first if it is needed (`GET /v1/projects/{id}/export`).

## Audit log

Every change above is recorded in the organisation's audit log, in the same
transaction as the change: organisation created or renamed, member added, role
changed, member removed (or left), project created, updated or deleted, key created or
revoked, budget set or removed, alert rule created, changed, removed or given a new secret,
provider key set or removed, replay run, from the dashboard or the `create-key` command. A change that does
nothing (the same name again, a key already revoked) records nothing. Entries
form a hash chain: each holds the SHA-256 of the one before, so editing,
removing or reordering an entry shows up
([decision 0024](../decisions/0024-tamper-evident-audit-log.md)).

| Route | Who | What it returns |
|---|---|---|
| `GET /v1/organizations/{id}/audit?before=&limit=` | member | Entries newest first: `limit` 1–100 (default 50); `before` is the `nextBefore` of the previous page |
| `GET /v1/organizations/{id}/audit/verify` | member | Recomputes the whole chain and reports whether it is intact |

```json
GET /v1/organizations/0193…/audit?limit=1
200 {
  "items": [{
    "seq": 6, "at": "2026-12-06T10:15:30.123456+00:00",
    "actor": { "id": "0193…", "login": "octocat" },
    "action": "key.created", "projectId": "0193…", "subject": "0193…",
    "details": { "name": "production", "prefix": "q7hm2xb4ka" },
    "hash": "654a3a67…"
  }],
  "nextBefore": 6
}
```

`actor` is `null` for the command line; its `login` is the one the user had
when they acted. `subject` is the key or user the action was about. `details`
are strings: names, slugs, roles, key prefixes, retention and budget settings,
never a key. A `budget.updated` entry holds the budget as it now is:
`policy`, `monthlyUsd` and `dailyUsd` when set, and `downgrades` as
`openai/gpt-4.1 to gpt-4.1-mini; …` (or `"20 pairs"` when the list is too long
for an entry).
`alert.created` holds the rule (`name`, `metric`, `comparison`, `threshold`,
`windowMinutes`, `enabled` and `webhookHost`, the webhook's host only, since
its path can hold a token); `alert.updated` the rule's name and what changed;
`alert.removed` and `alert.secret_rotated` its name. Their `subject` is the
rule's id. `provider_key.set` holds the `provider` and whether it `replaced`
a key, `provider_key.removed` the `provider`; their `subject` is the
provider. `replay.run` holds the `traceId`, `spanId`, `provider`, `model`,
`maxTokens` and whether the prompt was `edited`; its `subject` is the span.
`evaluator.created` holds the evaluator (`name`, `kind`, `enabled`, and
`rule`, `value`, `spanName` and `model` when set); `evaluator.updated` its name
and what changed, with an empty value for one that was cleared;
`evaluator.removed` its name; `evaluator.checked_recent` its name, the
`calls` checked and `since` when. Their `subject` is the evaluator's id.
`project.deleted` holds the project's `name` and `slug`, so the entry still
reads after the project is gone.

```json
GET /v1/organizations/0193…/audit/verify
200 {"intact": false, "entries": 2, "head": {"seq": 6, "hash": "654a3a67…"},
     "broken": {"seq": 3, "reason": "changed", "entry": {"seq": 3, …}}, "checkedAt": "…"}
```

`entries` counts the entries found intact before the first broken link, and
`head` is the recorded end of the chain: keep a copy of its `hash` somewhere
else to detect a rewrite of the whole chain. `reason` is one of:

| `reason` | Meaning |
|---|---|
| `changed` | The entry's content no longer matches its hash |
| `unlinked` | The entry does not point to the entry before it: that one was rewritten, or entries were reordered |
| `missing` | An entry is gone: a gap in the sequence, or the newest entries (`entry` is `null`) |
| `head` | The recorded head does not match the last entry |

## Budget Guard

A project's monthly and daily budget, and what the SDK does once one is
reached ([decision 0026](../decisions/0026-budget-guard.md)). Members read the
budget and the forecast; owners change the budget.

| Route | Who | What it does |
|---|---|---|
| `GET /v1/projects/{id}/budget` | member | The budget (`null` without one) and where spend stands: today, this month, and the forecast of both |
| `PUT /v1/projects/{id}/budget` | owner | Sets the budget, evaluates it and publishes the guard state at once; answers like `GET` |
| `DELETE /v1/projects/{id}/budget` | owner | Removes it (`204`, idempotent); the SDK stops applying a policy at its next refresh |

```json
PUT /v1/projects/0193…/budget
{ "monthlyUsd": 400, "dailyUsd": 25, "policy": "downgrade",
  "downgrades": [ { "provider": "openai", "from": "gpt-4.1", "to": "gpt-4.1-mini" } ] }
```

- **Limits:** at least one of `monthlyUsd` and `dailyUsd`, each from 0.01 to
  1,000,000 US dollars in whole cents. Months and days are UTC.
- **`policy`:** `warn` (log and mark the span), `downgrade` (call the paired
  cheaper model; needs at least one pair) or `block` (raise `BudgetExceeded`).
  A policy acts only once a period's spend has reached its limit.
- **`downgrades`:** up to 20 pairs of models of one provider. Providers are
  lowercase; model ids are 1–128 visible ASCII characters; a model is paired
  once and never with itself. The pairs are kept when the policy changes, but
  the SDK only receives them with `downgrade`.

```json
GET /v1/projects/0193…/budget
200 {
  "budget": { "monthlyUsd": 400, "dailyUsd": 25, "policy": "downgrade",
              "downgrades": [ … ], "updatedAt": "2026-12-06T09:12:44+00:00" },
  "status": {
    "evaluatedAt": "2026-12-06T12:00:00+00:00", "state": "nearing", "period": "month",
    "day": {
      "start": "2026-12-06T00:00:00+00:00", "end": "2026-12-07T00:00:00+00:00",
      "spentUsd": 6, "limitUsd": 25, "state": "ok",
      "lowUsd": 14.2, "midUsd": 16, "highUsd": 17.8,
      "actual": [ { "at": "2026-12-06T00:00:00+00:00", "spentUsd": 0 }, … ],
      "cone": [ { "at": "2026-12-06T12:00:00+00:00", "lowUsd": 6, "midUsd": 6, "highUsd": 6 }, … ]
    },
    "month": { "…": "the same, per day" }
  }
}
```

- **`state`** per period: `exceeded` once spend reaches the limit, `nearing`
  from 80% of it or when `midUsd` is over it, `ok` otherwise (and always
  without a limit). The status's `state` is the worse of the two, and `period`
  says which one set it (the month on a tie; `null` when both are `ok`).
- **Forecast:** `midUsd` is where the period is expected to end, and `lowUsd`
  to `highUsd` the 10th to 90th percentile. The day expects each remaining hour
  to cost what that hour cost on average over the last 7 days; the month
  spreads the mean and spread of the last 14 days over the days left. Days
  before the project's first call are not counted.
- **`actual`** is spend so far, at every hour (day) or midnight (month) from the
  start of the period, then now. **`cone`** runs from now to the end of the
  period at the same steps.
- Spend is the cost of model calls from the price list, so calls to models
  without a price do not count, and it trails the calls by seconds.

## Provider keys

A project's own keys for the LLM providers Replay calls
([decision 0035](../decisions/0035-replay-with-project-provider-keys.md)).
Pulse never pays for a project's calls: Replay uses these keys only. Members
see which providers have a key; owners set and remove them. No response, log
line or audit entry carries a key.

| Route | Who | What it does |
|---|---|---|
| `GET /v1/projects/{id}/provider-keys` | member | The providers Replay can call and the keys the project has for them |
| `PUT /v1/projects/{id}/provider-keys/{provider}` | owner | Sets or replaces the key for `openai` or `anthropic` |
| `DELETE /v1/projects/{id}/provider-keys/{provider}` | owner | Removes it (`204`, idempotent) |

```json
PUT /v1/projects/0193…/provider-keys/openai
{ "key": "…" }

200 { "provider": "openai", "hint": "a1B2", "updatedAt": "2026-12-07T18:25:10+00:00" }

GET /v1/projects/0193…/provider-keys
200 {
  "providers": [ "openai", "anthropic" ],
  "keys": [ { "provider": "openai", "hint": "a1B2", "updatedAt": "2026-12-07T18:25:10+00:00" } ]
}
```

- **`key`:** 20 to 512 printable ASCII characters, no spaces. Only the shape
  is checked; the first replay shows whether the provider accepts it.
- **`hint`:** the key's last four characters, to tell keys apart.
- **At rest** the key is encrypted with ASP.NET Data Protection and bound to
  its project and provider. Changes are audited as `provider_key.set` (with
  `replaced`) and `provider_key.removed`, naming the provider only.

## Replay

Re-runs a recorded model call on another model, or with an edited prompt,
with the project's own provider key, and answers with both sides: output,
tokens, cost and latency
([decision 0035](../decisions/0035-replay-with-project-provider-keys.md)).

| Route | Who | What it does |
|---|---|---|
| `GET /v1/projects/{id}/traces/{traceId}/spans/{spanId}/replay` | member | The prompt a replay would send, and the recorded provider, model and token limit; or why the span cannot be replayed |
| `POST /v1/projects/{id}/traces/{traceId}/spans/{spanId}/replay` | owner | Runs the replay and answers with both sides |

```json
GET /v1/projects/0193…/traces/0193a0b4…abcd/spans/0000000000000002/replay
200 {
  "provider": "openai", "model": "gpt-4.1", "maxTokens": 256,
  "prompt": {
    "system": "Be brief.",
    "messages": [ { "role": "user", "text": "Where is my order?" } ]
  },
  "problem": null
}

POST /v1/projects/0193…/traces/0193a0b4…abcd/spans/0000000000000002/replay
{ "provider": "openai", "model": "gpt-4.1-mini" }

200 {
  "original": {
    "provider": "openai", "model": "gpt-4.1", "output": "It ships tomorrow.",
    "inputTokens": 1000, "outputTokens": 500, "costUsd": 0.006,
    "durationMs": 1200, "finishReason": "stop"
  },
  "replay": {
    "provider": "openai", "model": "gpt-4.1-mini-2025-04-14", "output": "Tomorrow.",
    "inputTokens": 1000, "outputTokens": 100, "costUsd": 0.00056,
    "durationMs": 840.5, "finishReason": "stop"
  },
  "prompt": { "system": "Be brief.", "messages": [ { "role": "user", "text": "Where is my order?" } ] },
  "edited": false,
  "maxTokens": 256
}
```

- **`provider`** is `openai` or `anthropic`, and the project needs a
  [provider key](#provider-keys) for it. **`model`** is the provider's model
  id. **`maxTokens`** (1 to 8,192) is optional: by default it is the span's
  recorded `gen_ai.request.max_tokens`, or 1,024, held to 8,192.
- **Editing the prompt.** Send `system` (optional) and `messages`, a list of
  `{ "role": "user" | "assistant", "text": "…" }` with at least one user
  turn, to send that instead of the recorded prompt. Sampling settings are
  not carried over.
- **What can be replayed.** Text conversations in the shapes the SDKs and
  OpenTelemetry's GenAI conventions record: OpenAI chat and Responses,
  Anthropic Messages, Gemini contents and `gen_ai.input.messages`. A span
  with images, files, tool calls or tool results, or whose prompt was stored
  truncated, cannot be replayed as recorded: the preview's `problem` says why.
  An edited prompt still can be.
- **Costs** come from the same price catalog as the traces. The replay is
  not recorded as a span: it does not count towards the project's cost,
  budgets or alerts.
- **Outbound calls** go only to `api.openai.com` and `api.anthropic.com`,
  fenced like webhooks: no private, loopback or link-local addresses, no
  proxy or redirects, a 10-second connect timeout, a 60-second limit for the
  whole call, at most 1 MiB of answer, no retries.
- **Audit.** Each run is recorded as `replay.run` before the call goes out,
  with the trace, span, provider, model, token limit and whether the prompt
  was edited: never the prompt, the output or the key.
- **Errors:**
  - `422 replay_unsupported` when the recorded prompt cannot be replayed
    (`detail` says why); `400 validation_failed` for an edited one.
  - `409 provider_key_missing` or `provider_key_unreadable` when the project
    has no usable key for the provider.
  - `429 rate_limited`, with `Retry-After`, past 10 replays a minute for the
    project or 60 for the instance.
  - `502 replay_failed` (or `504` when the provider did not answer in time),
    with a `failure` field: `key_rejected`, `refused`, `rate_limited`,
    `timeout`, `network`, `unreadable` or `provider_error`. The provider's
    own error is never passed on.

## Alerts

Rules that watch a project's numbers and call a webhook when one crosses a
threshold, and again when it is back
([decision 0028](../decisions/0028-alerts-with-signed-webhooks.md)). Members
read the rules, their events and their deliveries; owners change them. The
workers evaluate every enabled rule every 30 seconds and send the webhooks;
the API never makes an outbound request.

| Route | Who | What it does |
|---|---|---|
| `GET /v1/projects/{id}/alerts` | member | The rules, the events of the last 30 days (and any still open), the latest 100 deliveries, and `maxRules` |
| `POST /v1/projects/{id}/alerts` | owner | Adds a rule (`201`) with its signing secret, shown in this response only |
| `PUT /v1/projects/{id}/alerts/{ruleId}` | owner | Replaces the rule's settings; answers with the rule |
| `DELETE /v1/projects/{id}/alerts/{ruleId}` | owner | Removes the rule with its events and deliveries (`204`, idempotent) |
| `POST /v1/projects/{id}/alerts/{ruleId}/secret` | owner | A new signing secret, shown once; the old one stops working at once |
| `POST /v1/projects/{id}/alerts/{ruleId}/test` | owner | Queues an `alert.test` delivery (`202 {"deliveryId": …}`); at most 5 per rule an hour |

```json
POST /v1/projects/0193…/alerts
{ "name": "Checkout errors", "metric": "error_rate", "comparison": "above",
  "threshold": 3, "windowMinutes": 10, "webhookUrl": "https://hooks.example.com/pulse" }

201 {
  "rule": {
    "id": "0193…", "name": "Checkout errors", "metric": "error_rate", "comparison": "above",
    "threshold": 3, "windowMinutes": 10,
    "webhookUrl": "https://hooks.example.com/pulse", "webhookHost": "hooks.example.com",
    "enabled": true, "state": "ok", "stateSince": "2026-12-06T12:00:00+00:00",
    "lastValue": null, "evaluatedAt": null,
    "createdAt": "2026-12-06T12:00:00+00:00", "updatedAt": "2026-12-06T12:00:00+00:00"
  },
  "secret": "pulse_whsec_3q2-…"
}
```

- **`metric`** over the last `windowMinutes` (1–1,440) of the project's calls:
  `error_rate` (% of calls that failed, 0–100), `cost` (US dollars, 0–1,000,000),
  `p95_latency` (milliseconds, 0–3,600,000) or `calls` (a whole number). Two
  decimals at most. Error rate and p95 latency need at least 10 calls in the
  window; with fewer, the rule has no value and does not fire.
- **`comparison`** is `above` or `below`. "No traffic for 10 minutes" is
  `calls` `below` `1` over `10`.
- **`webhookUrl`** is `https://` only, without a user name or password, and not
  an address that is private, local or reserved. The workers check every
  address the host resolves to again before each attempt (see
  [Configuration](#configuration) for receivers on your own network). Members
  see `webhookUrl` as `null`, and `webhookHost` only.
- **`enabled`** defaults to `true`; on `PUT`, leaving it out keeps it.
- A project holds at most 20 rules (`409 limit_reached`).
- **`state`** is `ok` or `firing`, since `stateSince`; `lastValue` is what the
  last evaluation saw (`null` with too few calls). Turning off, or changing the
  condition of, a firing rule closes its event and queues an `alert.resolved`
  delivery without a value; the rule is evaluated afresh in the next round.
  Renaming it or changing its webhook leaves it as it is.

```json
GET /v1/projects/0193…/alerts
200 {
  "rules": [ { "id": "0193…", "state": "firing", "lastValue": 4.2, "…": "…" } ],
  "events": [ { "id": "0193…", "ruleId": "0193…", "firedAt": "…", "firedValue": 4.2,
                "resolvedAt": null, "resolvedValue": null } ],
  "deliveries": [ { "id": "0193…", "ruleId": "0193…", "eventId": "0193…", "kind": "firing",
                    "status": "pending", "attempts": 1, "createdAt": "…", "lastAttemptAt": "…",
                    "nextAttemptAt": "…", "lastStatusCode": 503, "lastError": "http_status" } ],
  "maxRules": 20
}
```

A delivery is `pending` until it is `delivered` (the receiver answered `2xx`)
or `failed`: after a failed attempt it is tried again 30 seconds, 2, 10 and
30 minutes, then 2 hours later, and the sixth failure gives up. `lastError`
is one of `invalid_url`, `blocked_address` (the host resolved to an address
webhooks may not reach), `dns`, `connect`, `tls`, `timeout` (10 seconds),
`redirect` (a `3xx`, never followed), `http_status` (with `lastStatusCode`)
or `secret` (rotate the secret). The receiver's response body is never read.

### Webhooks

Each delivery is a `POST` of JSON, at most 16 KiB, with these headers:

| Header | Value |
|---|---|
| `Pulse-Signature` | `t=<unix seconds>,v1=<hex HMAC-SHA256 of "<t>." + body, keyed with the rule's secret>` |
| `Pulse-Delivery` | The delivery's id: the same on every retry, so a receiver can drop one it already handled |
| `Pulse-Event` | `alert.firing`, `alert.resolved` or `alert.test` |
| `Content-Type` | `application/json; charset=utf-8` |
| `User-Agent` | `Pulse-Webhook/1` |

```json
{
  "type": "alert.firing",
  "deliveryId": "0193a7c2-…",
  "createdAt": "2026-12-06T12:00:00+00:00",
  "text": "Checkout errors is firing in Shop: error rate above 3% over the last 10 minutes, now 4.2%.",
  "project": { "id": "0193…", "name": "Shop" },
  "rule": { "id": "0193…", "name": "Checkout errors", "metric": "error_rate",
            "comparison": "above", "threshold": 3, "windowMinutes": 10 },
  "value": 4.2,
  "firedAt": "2026-12-06T12:00:00+00:00",
  "resolvedAt": null
}
```

`text` is a sentence a chat tool can post as it is. Check the signature over
the raw body before parsing it, compare in constant time, and refuse a
timestamp more than five minutes from your clock. More than one `v1=` may
appear; accept the request if any matches. With the secret
`pulse_whsec_test`, the body `{"type":"alert.test"}` and `t=1733500000`, the
signature is `v1=a04be9901f823561fff73fb8f0ed09d255f5755a60312884147b0c9a2063df0c`.

```python
import hashlib, hmac, time

def verify(header: str, secret: str, body: bytes, tolerance: int = 300) -> bool:
    parts = [part.split("=", 1) for part in header.split(",") if "=" in part]
    timestamp = next((value for key, value in parts if key == "t"), "")
    if not timestamp.isdigit() or abs(time.time() - int(timestamp)) > tolerance:
        return False
    expected = hmac.new(secret.encode(), timestamp.encode() + b"." + body, hashlib.sha256).hexdigest()
    return any(hmac.compare_digest(expected, value) for key, value in parts if key == "v1")
```

```js
import { createHmac, timingSafeEqual } from "node:crypto";

// body: the raw request body as a Buffer, before any JSON parsing.
export function verify(header, secret, body, toleranceSeconds = 300) {
  const parts = header.split(",").map((part) => part.split("="));
  const timestamp = parts.find(([key]) => key === "t")?.[1] ?? "";
  if (!/^\d+$/.test(timestamp) || Math.abs(Date.now() / 1000 - Number(timestamp)) > toleranceSeconds) return false;
  const expected = createHmac("sha256", secret).update(`${timestamp}.`).update(body).digest();
  return parts
    .filter(([key]) => key === "v1")
    .some(([, value]) => {
      const given = Buffer.from(value ?? "", "hex");
      return given.length === expected.length && timingSafeEqual(given, expected);
    });
}
```

## Evaluators

Checks a project runs on the replies of its model calls, each a pass or a fail
with a reason ([decision 0044](../decisions/0044-evals.md)). A **rule** is
checked by Pulse itself: the workers check every new model call as they store
it, and the API previews rules and checks recent calls on request. A **judge**
is a model that grades a sample of new calls against a criterion, with the
project's own provider key; the workers queue and grade them. Members read
evaluators and results and preview rules; owners add, change and remove
evaluators and check recent calls with a rule.

| Route | Who | What it does |
|---|---|---|
| `GET /v1/projects/{id}/evaluators?days=7` | member | The evaluators, their passes and checks per UTC day and model, and what each judge spent per UTC day, over the last `days` UTC days, today included (1–30, default 7), and `maxEvaluators` |
| `POST /v1/projects/{id}/evaluators` | owner | Adds an evaluator (`201`) |
| `PUT /v1/projects/{id}/evaluators/{evaluatorId}` | owner | Replaces its settings; answers with the evaluator |
| `DELETE /v1/projects/{id}/evaluators/{evaluatorId}` | owner | Removes it and every result it wrote (`204`, idempotent) |
| `POST /v1/projects/{id}/evaluators/preview` | member | Checks a rule on the 20 most recent matching calls of the last 7 days; stores nothing |
| `POST /v1/projects/{id}/evaluators/{evaluatorId}/check-recent` | owner | Checks up to 500 matching calls of the last 7 days with a rule and stores the results |
| `GET /v1/projects/{id}/evaluators/{evaluatorId}/results?failed=true&days=7` | member | Its 100 most recent results of the last `days` UTC days, newest first; `failed=true` lists failures only |

```json
POST /v1/projects/0193…/evaluators
{ "name": "Mentions a refund", "rule": "contains", "value": "refund", "spanName": "answer_ticket" }

201 {
  "id": "0193…", "name": "Mentions a refund", "kind": "rule", "rule": "contains", "value": "refund",
  "spanName": "answer_ticket", "model": null, "enabled": true,
  "createdAt": "2026-12-12T12:00:00+00:00", "updatedAt": "2026-12-12T12:00:00+00:00"
}

POST /v1/projects/0193…/evaluators
{ "name": "Polite", "kind": "judge", "criterion": "Answers politely, without blaming the customer.",
  "judgeProvider": "anthropic", "judgeModel": "claude-haiku-5-5", "samplePercent": 20, "dailyLimit": 100 }

201 {
  "id": "0193…", "name": "Polite", "kind": "judge", "rule": null, "value": null, "spanName": null, "model": null,
  "enabled": true, "createdAt": "…", "updatedAt": "…",
  "criterion": "Answers politely, without blaming the customer.", "judgeProvider": "anthropic",
  "judgeModel": "claude-haiku-5-5", "samplePercent": 20, "dailyLimit": 100, "lastError": null, "lastErrorAt": null
}

GET /v1/projects/0193…/evaluators
200 {
  "evaluators": [ { "id": "0193…", "name": "Mentions a refund", "…": "…" } ],
  "tallies": [ { "evaluatorId": "0193…", "day": "2026-12-12", "model": "gpt-5", "passed": 41, "checked": 44 } ],
  "usage": [ { "evaluatorId": "0193…", "day": "2026-12-12", "calls": 96, "inputTokens": 81233,
               "outputTokens": 4120, "costUsd": 0.0102, "unpriced": 0 } ],
  "days": 7, "maxEvaluators": 20
}

POST /v1/projects/0193…/evaluators/0193…/check-recent
200 { "checked": 312, "passed": 298, "skipped": 4 }
```

- **`rule`** and **`value`:** `contains` and `not_contains` take a text of 1–200
  characters and ignore case; `matches` takes a regular expression of 1–300
  characters, ignores case and runs on .NET's non-backtracking engine, so
  lookarounds, backreferences, atomic groups and conditionals are refused;
  `json` takes no value and passes a JSON object or array, with or without a
  Markdown code fence; `max_length` takes a whole number of characters,
  1–100,000.
- **`criterion`**, for a judge, is what a good reply does, in plain words
  (1–1,000 characters). **`judgeProvider`** is `openai` or `anthropic`, and
  **`judgeModel`** a model id of that provider. **`samplePercent`** (1–100,
  default 10) is the share of matching new calls the judge grades: the same
  calls whatever retries happen. **`dailyLimit`** (1–10,000, default 200) is
  the most calls it grades in a UTC day.
- **A judge needs the project's key** for its provider (see Replay); an
  enabled judge cannot be saved without one (`409 provider_key_missing`). A
  turned-off judge can, so an owner can always stop one. A judge is not
  previewed and does not check recent calls (`409 judge_grades_new_calls`):
  both would spend the project's credits at once.
- **`spanName`** and **`model`** narrow the evaluator to model calls with that
  span name or model; leave them out to check every model call.
- **`kind`** is `rule` or `judge`. Left out, a new evaluator is a rule, and a
  saved one keeps its kind, which never changes. **`enabled`** defaults to
  `true`; on `PUT`, leaving it out keeps it. A project holds at most 20
  evaluators (`409 limit_reached`).
- **A judge's `usage`** per UTC day counts its calls, tokens and cost;
  `unpriced` counts calls to a model Pulse has no price for. Grading calls
  are not spans: they count towards no budget or alert. **`lastError`** is
  why the judge last stopped grading a call (`key_missing`, `key_unreadable`,
  `key_rejected`, `refused`, `no_verdict`, `rate_limited`, `provider_error`,
  `timeout`, `network`, `unreadable`), cleared by its next verdict.
- **The reply** is read the way Replay reads it. A call stored without its
  reply (content capture off, or the reply cut short at 32 KB) is not checked:
  a preview shows it with `passed: null`, and a recent check counts it as
  `skipped`.
- **Results** keep the span name, model and start of the call they checked,
  link to it by `traceId` and `spanId`, and are kept as long as the call is.
  Changing an evaluator keeps its earlier results; checking recent calls again
  replaces the results on the same calls.
- **Audited** as `evaluator.created`, `evaluator.updated` (only what changed;
  an empty value means it was cleared), `evaluator.removed` and
  `evaluator.checked_recent` (`calls`, `since`), never with a call's content.
  A judge's entries carry its criterion, provider, model, sample and limit.

## Dead letters

Batches Pulse accepted but could not store: an entry the workers failed on
three times because of its data, or one they could not read
([decision 0041](../decisions/0041-dead-letters-per-project.md)). Each belongs
to its project. Members see what failed and why, never the content; owners
send them back to the ingest stream or delete them.

| Route | Who | What it does |
|---|---|---|
| `GET /v1/projects/{id}/dead-letters` | member | 50 at a time, newest first; `?before=` takes the `next` of the previous page |
| `POST /v1/projects/{id}/dead-letters/{deadLetterId}/retry` | owner | Sends one back to the ingest stream (`202`) |
| `POST /v1/projects/{id}/dead-letters/retry` | owner | Sends back every one there is now, oldest first, until the stream is full (`202`) |
| `DELETE /v1/projects/{id}/dead-letters/{deadLetterId}` | owner | Deletes one (`204`, idempotent) |
| `DELETE /v1/projects/{id}/dead-letters` | owner | Deletes all, and the count of those not kept (`204`) |

```json
GET /v1/projects/0193…/dead-letters
200 {
  "items": [ {
    "id": "0193…", "failedAt": "2026-12-10T09:00:04+00:00", "receivedAt": "2026-12-10T08:57:01+00:00",
    "expiresAt": "2026-12-17T08:57:01+00:00", "error": "PostgresException: 22021: invalid byte sequence",
    "failures": 3, "spans": 12, "traces": 2, "spanNames": [ "chat", "retrieve" ]
  } ],
  "next": null, "total": 1, "notKept": 0, "lastNotKeptAt": null, "limit": 1000
}

POST /v1/projects/0193…/dead-letters/retry
202 { "retried": 1, "remaining": 0 }
```

- **`error`:** the exception's type and message, at most 1,000 characters,
  never a stack trace. `failures` is `0` for an entry the workers could not
  read; then `receivedAt` is `null` and the counts are `0`.
- **`spanNames`:** up to five distinct span names, to recognise the batch.
- **Kept** for the project's retention, at most 7 days from receipt
  (`expiresAt`), and gone with the project.
- **`limit`:** a project keeps at most 1,000. Later ones are only counted:
  `notKept`, the last at `lastNotKeptAt`; the count resets a week after the
  last one, or when an owner deletes all.
- **Retrying** puts the original batch back on the stream as it was received,
  through the same backlog limit as ingest. When the stream is full nothing
  more is sent: `retry` answers [`ingest_busy`](#ingest_busy) if it sent none,
  otherwise `202` with what is left. A batch that fails again comes back as a
  new dead letter. Spans already stored are not stored twice.
- **Audited** as `dead_letters.retried` (`count`, `spans`) and
  `dead_letters.deleted` (`count`, and `notKept` when the count was deleted too).

## Traces and metrics

Every member of the project's organisation reads; anyone else gets
`404 not_found` ([decision 0017](../decisions/0017-query-api-for-traces-and-metrics.md)).
Times are RFC 3339 (`2026-12-02T12:00:00Z`; encode `+` as `%2B` in a URL);
trace ids are 32 and span ids 16 lowercase hex characters, as in the
[ingest API](ingest.md). Empty parameters count as absent.

| Route | What it returns |
|---|---|
| `GET /v1/projects/{id}/traces` | Traces that started in a window: newest first a page at a time, or the slowest or costliest |
| `GET /v1/projects/{id}/traces/summary` | Totals over the traces a filter matches: count, failures, tokens, cost and duration percentiles |
| `GET /v1/projects/{id}/traces/{traceId}?at=` | One trace and its spans in waterfall order, without their content |
| `GET /v1/projects/{id}/traces/{traceId}/spans/{spanId}?at=` | One span's `input`, `output` and `attributes` |
| `GET /v1/projects/{id}/sessions` | The sessions of a window: latest activity first a page at a time, or the busiest or costliest |
| `GET /v1/projects/{id}/sessions/summary` | Totals over the sessions a filter matches |
| `GET /v1/projects/{id}/sessions/turns?session=` | One session as a conversation: its traces, oldest first, with what was asked and answered |
| `GET /v1/projects/{id}/users` | The users of a window: the costliest, the busiest or those with the most failures, or latest activity first a page at a time |
| `GET /v1/projects/{id}/users/summary` | Totals over the users a filter matches, and how uneven their cost is |
| `GET /v1/projects/{id}/metrics/models` | Calls, errors, tokens, cost and latency per model, with time series |
| `GET /v1/projects/{id}/metrics/privacy` | What the SDK's Privacy Shield masked, by kind, over time and by span name: counts only |
| `GET /v1/projects/{id}/metrics/feedback` | How people rated the window's answers: totals and a time series |
| `GET /v1/projects/{id}/prompts` | The prompts the app's model calls used, each with its latest versions |
| `GET /v1/projects/{id}/prompts/versions?name=` | One prompt's versions side by side: calls, cost, latency, a series each, each evaluator's verdicts and people's ratings |
| `GET /v1/projects/{id}/simulations/model-swap` | The window's model calls re-priced at another model's price |
| `GET /v1/prices` | Every model Pulse can price, with its price now |

### Listing traces

| Parameter | Meaning |
|---|---|
| `from`, `to` | Window on the trace start, `[from, to)`. Default: the 24 hours before `to`, which defaults to now. At most 92 days. |
| `status` | `ok` or `error` (a trace is `error` if any span failed) |
| `provider`, `model` | Traces with a span from this provider (any case) or of this exact model |
| `prompt`, `promptVersion` | Traces with a model call made with this exact [prompt](#prompt-versions), and with `promptVersion` only those of this version of it; `promptVersion` needs `prompt`. With `provider` or `model`, one call has to match them all. |
| `tag` | Repeat for traces carrying all of these tags (up to 10) |
| `user`, `session` | The trace's `userRef` or `sessionRef`, exactly |
| `name` | Case-insensitive part of the trace name; `%` and `_` are plain characters |
| `minDurationMs` | Traces that took at least this many milliseconds, first span start to last span end |
| `minCostUsd` | Traces whose model calls cost at least this many US dollars in total, such as `0.05` |
| `feedback` | Traces people [rated](ingest.md#user-feedback): `up`, `down`, `any`, or `comment` for those rated with a comment |
| `sort` | `newest` (default), `slowest` or `costliest` |
| `limit` | 1–100, default 50 |
| `cursor` | `nextCursor` of the previous page, with the same other parameters; `newest` only |

```json
GET /v1/projects/0193…/traces?status=error&limit=1
{
  "items": [{
    "traceId": "4bf92f3577b34da6a3ce929d0e0e4736", "name": "answer_ticket",
    "startedAt": "2026-12-02T11:59:50Z", "endedAt": "2026-12-02T11:59:53Z", "durationMs": 3000,
    "status": "error", "userRef": "user-42", "sessionRef": null, "tags": ["support"],
    "spanCount": 3, "errorCount": 1, "inputTokens": 1600, "outputTokens": 700,
    "costUsd": 0.0088, "models": ["gpt-4.1-2025-04-14"],
    "feedback": { "rating": "down", "comment": "It answered another question.", "ratedAt": "2026-12-02T12:01:10Z" }
  }],
  "nextCursor": "AAZhpWFJ-YBL-S81d7NNpqPOkp0ODkc2"
}
```

`feedback` is what a person thought of the answer, or `null`; its `comment` is
`null` when they wrote none.

`nextCursor` is `null` on the last page. Pages are ordered by `startedAt`,
then `traceId`, so they never repeat or skip a trace; a trace that is still
receiving spans can move if an earlier span arrives.

With `sort=slowest` or `sort=costliest` the list is the top `limit` traces of
the window, longest or most expensive first (ties by `traceId`), and
`nextCursor` is always `null`. A `cursor` with those orders gives
`400 validation_failed` ([decision 0023](../decisions/0023-ask-pulse-typed-queries.md)).

### Trace totals

`GET /v1/projects/{id}/traces/summary` takes the list's filters (`from`, `to`,
`status`, `provider`, `model`, `prompt`, `promptVersion`, `tag`, `user`,
`session`, `name`, `minDurationMs`, `minCostUsd`, `feedback`) and totals every
trace they match. Ask Pulse uses it to answer questions such as "what did user
42 cost this week".

```json
GET /v1/projects/0193…/traces/summary?user=user-42&from=2026-11-28T00:00:00Z
{
  "from": "2026-11-28T00:00:00Z", "to": "2026-12-05T12:00:00Z",
  "traces": 18, "errorTraces": 2, "inputTokens": 41200, "outputTokens": 9300,
  "costUsd": 0.1568, "p50Ms": 2840.5, "p95Ms": 7120
}
```

`p50Ms` and `p95Ms` are exact percentiles of trace durations, `null` when
nothing matched. A trace stored on two days counts once.

### One trace

Pass the trace's `startedAt` as `at` (lists return it): the lookup then reads
only the days around it. Without `at` it searches the longest retention.

```json
GET /v1/projects/0193…/traces/4bf92f3577b34da6a3ce929d0e0e4736?at=2026-12-02T11:59:50Z
{
  "trace": { "traceId": "4bf9…4736", "name": "answer_ticket", "status": "error", "…": "as in the list" },
  "metadata": { "plan": "pro" },
  "spans": [
    { "spanId": "0000000000000001", "parentSpanId": null, "depth": 0, "kind": "agent", "name": "answer_ticket",
      "startedAt": "…", "endedAt": "…", "durationMs": 3000, "status": "ok", "errorMessage": null,
      "provider": null, "model": null, "inputTokens": null, "outputTokens": null, "costUsd": null,
      "cacheReadTokens": null, "cacheWriteTokens": null, "cacheSavedUsd": null, "firstTokenMs": null,
      "guard": null, "prompt": null, "errorId": null },
    { "spanId": "0000000000000002", "parentSpanId": "0000000000000001", "depth": 1, "kind": "llm", "…": "…",
      "model": "gpt-4.1-mini", "firstTokenMs": 412.5,
      "guard": { "action": "downgrade", "reason": "exceeded", "period": "day", "requestedModel": "gpt-4.1" },
      "prompt": { "name": "answer_ticket", "version": "4" } }
  ],
  "truncated": false,
  "evals": [
    { "spanId": "0000000000000002", "evaluatorId": "0193…", "name": "Mentions a refund",
      "passed": false, "reason": "Does not contain \"refund\".", "evaluatedAt": "…" }
  ]
}
```

Spans come depth-first, children by start time, with their `depth` below the
root. A span whose parent never arrived is shown as a root. At most 2 000 spans
are returned (`truncated: true` beyond that).

`evals` are the [evaluators'](#evaluators) results on the trace's model calls,
by span start and then in the order the evaluators were added, under each
evaluator's current name; at most 2 000.

`cacheReadTokens` and `cacheWriteTokens` are the parts of `inputTokens` read
from and written to the provider's prompt cache, and `cacheSavedUsd` is what
the cache saved against the plain input price, negative when it wrote more than
it read ([decision 0042](../decisions/0042-prompt-cache-pricing.md)). All three
are `null` for a call that did not use the cache.

`firstTokenMs` is how long a streamed model call took to send its first token
([decision 0054](../decisions/0054-time-to-first-token.md)). It is `null` for a
call that did not stream, and for calls stored before Pulse read it.

`errorId` names the [error](#errors) a failed span is one of. It is `null` for
a span that failed because one inside it did, and for spans stored before
Pulse grouped errors.

`guard` says what Budget Guard did to the call, read from the `pulse.guard.*`
attributes the SDK sets, or is `null`. `action` is `warn`, `downgrade` or
`block`; `reason` is `exceeded` or `unreachable`; `period` is `day` or
`month`; `requestedModel` is the model the app asked for, on a downgrade. A
span with any other `pulse.guard.action` has no guard, and any other value of
the rest reads as `null`.

`prompt` is the [prompt](#prompt-versions) a model call was made with, or
`null`; its `version` is `null` when the app gave none.

Content is fetched per span:

```json
GET /v1/projects/0193…/traces/4bf9…4736/spans/0000000000000002?at=2026-12-02T11:59:50Z
{ "spanId": "0000000000000002", "input": {"messages": […]}, "output": {"content": "…"}, "attributes": {"temperature": 0.2} }
```

Trace content is whatever the instrumented application sent (after Privacy
Shield in the SDK): display it as text, never as HTML.

### App sessions

A session is the traces that share a `sessionRef`, such as a chat
([decision 0049](../decisions/0049-sessions.md)). The app names it; traces
without one are not here.

| Parameter | Meaning |
|---|---|
| `from`, `to` | Window on the trace start, as for the traces list. A session's numbers count only its traces in the window. |
| `status` | `error` for sessions with a failed trace, `ok` for those without one |
| `user` | Only this `userRef`'s traces, exactly |
| `sort` | `recent` (default: latest activity first), `busiest` (most traces) or `costliest` |
| `limit` | 1–100, default 50 |
| `cursor` | `nextCursor` of the previous page, with the same other parameters; `recent` only |

```json
GET /v1/projects/0193…/sessions?limit=1
{
  "items": [{
    "sessionRef": "chat-1", "userRef": "user-42",
    "startedAt": "2026-12-02T11:30:00Z", "endedAt": "2026-12-02T11:50:03Z", "durationMs": 1203000,
    "traces": 3, "errorTraces": 1, "inputTokens": 3000, "outputTokens": 1500, "costUsd": 0.018,
    "ratedUp": 1, "ratedDown": 0
  }],
  "nextCursor": "AAZhpT5NEMBjaGF0LTE"
}
```

`userRef` is that of the session's latest trace that names a user. `endedAt` is
when its last trace ended, which is what `recent` sorts by. `ratedUp` and
`ratedDown` count its traces that a person [rated](ingest.md#user-feedback).

`GET /v1/projects/{id}/sessions/summary` takes `from`, `to`, `status` and
`user`, and returns `sessions`, `errorSessions`, `traces`, `inputTokens`,
`outputTokens` and `costUsd` over every session they match.

`GET /v1/projects/{id}/sessions/turns` reads one session. Its `session` is the
`sessionRef`, exactly. Without `from` and `to` it covers the last 92 days, so
the conversation is whole. A session with no trace in the window is
`404 not_found`.

```json
GET /v1/projects/0193…/sessions/turns?session=chat-1
{
  "session": { "sessionRef": "chat-1", "traces": 3, "…": "as in the list" },
  "turns": [{
    "trace": { "traceId": "4bf9…4736", "name": "answer_ticket", "…": "as in the traces list" },
    "asked": "Where is my order?",
    "answered": "It ships tomorrow."
  }],
  "nextCursor": null
}
```

- **Turns** come oldest first, 50 at a time; pass `nextCursor` as `cursor` for
  the next ones.
- **`asked`** is the text of the root span's `input`: a string, the last user
  message of a conversation, or the only text value of an object. Without one,
  it is the last user message of the trace's first model call.
- **`answered`** is the text of the root span's `output`, or else that of the
  last model call; a last call that failed answered nothing.
- Both are at most 2,000 characters, and `null` when no content was captured,
  it was stored cut short, or it holds no plain text.

### App users

A user is the traces that share a `userRef`, the person your app says they were
for ([decision 0052](../decisions/0052-users.md)). These are your app's users,
not the people who sign in to Pulse. Traces without one are not here.

| Parameter | Meaning |
|---|---|
| `from`, `to` | Window on the trace start, as for the traces list. A user's numbers count only their traces in the window. |
| `status` | `error` for users with a failed trace, `ok` for those without one |
| `user` | Only this `userRef`, exactly |
| `sort` | `costliest` (default), `busiest` (most traces), `failing` (most failed traces) or `recent` (latest activity first) |
| `limit` | 1–100, default 50 |
| `cursor` | `nextCursor` of the previous page, with the same other parameters; `recent` only |

```json
GET /v1/projects/0193…/users?limit=1
{
  "items": [{
    "userRef": "user-42",
    "firstSeenAt": "2026-12-02T11:30:00Z", "lastSeenAt": "2026-12-02T11:51:03Z",
    "sessions": 2, "traces": 4, "errorTraces": 1,
    "inputTokens": 4000, "outputTokens": 2000, "costUsd": 0.024,
    "ratedUp": 1, "ratedDown": 0
  }],
  "nextCursor": null
}
```

`firstSeenAt` and `lastSeenAt` are when the first of their traces in the window
started and the last one ended. `sessions` counts the sessions those traces
name.

`GET /v1/projects/{id}/users/summary` takes `from`, `to`, `status` and `user`:

```json
GET /v1/projects/0193…/users/summary
{
  "from": "2026-12-01T12:00:00Z", "to": "2026-12-02T12:00:00Z",
  "users": 11, "errorUsers": 1, "traces": 11, "inputTokens": 11000, "outputTokens": 10000, "costUsd": 0.102,
  "topUsers": 2, "topCostUsd": 0.048, "unnamedTraces": 2
}
```

`topUsers` is a tenth of the users, rounded up, and `topCostUsd` what the
costliest that many cost together. `unnamedTraces` counts the traces of the
window that name no user, whatever the other parameters.

### Errors

| Parameter | Meaning |
|---|---|
| `from`, `to` | As for traces; the window applies to when each failed step started |
| `interval` | As for [model metrics](#model-metrics); the step of `series` |
| `kind` | `llm`, `tool`, `retrieval`, `chain` or `agent`: only failures of this kind of step |
| `model` | Only failed calls to this model, exactly |
| `sort` | `frequent` (default), `newest` by first time, or `recent` by last time |
| `limit` | 1 to 100, default 50 |

```json
GET /v1/projects/0193…/errors?from=2026-12-27T12:00:00Z&to=2026-12-28T12:00:00Z
{
  "from": "2026-12-27T12:00:00Z", "to": "2026-12-28T12:00:00Z", "interval": "15m",
  "totals": { "errors": 214, "groups": 6, "newGroups": 1, "traces": 198, "users": 143 },
  "series": [ { "at": "2026-12-27T12:00:00Z", "errors": 2 } ],
  "items": [
    { "id": "10aa3e501b1853315f1dc94dc14929a0", "kind": "tool", "name": "lookup_order",
      "message": "OrderServiceError: 503 Service Unavailable",
      "errors": 121, "traces": 121, "users": 96,
      "firstSeenAt": "2026-12-14T08:12:40Z", "lastSeenAt": "2026-12-28T11:58:03Z", "isNew": false,
      "models": [], "trend": [0, 0, 3, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 41, 58, 12, 1, 0, 1],
      "latest": { "traceId": "4bf9…4736", "spanId": "0000000000000003", "startedAt": "2026-12-28T11:58:03Z" } }
  ]
}
```

Failures of the same step with the same message are one error, whatever ids,
amounts and dates the message has in it
([decision 0055](../decisions/0055-errors.md)). `message` is the latest one. A
failure is counted where it started: a step that failed because a step inside
it did is left out.

`totals` cover every error the filters match, and `items` the top of them.
`users` counts the different users whose traces failed this way. `trend` splits
the window into 24 equal parts, and `models` names at most 5. Only steps of
`series` with errors are listed.

`firstSeenAt` is the first time still stored, which can be long before the
window; `isNew` is `true` when it is inside the window. `isNew` and `newGroups`
are `null` when the window starts before the project's retention, because then
nothing older is left to compare with. Failures stored by a version of Pulse
without this endpoint are not counted.

```json
GET /v1/projects/0193…/errors/10aa3e501b1853315f1dc94dc14929a0?from=…&to=…&interval=…
{
  "from": "…", "to": "…", "interval": "15m",
  "error": { "id": "10aa3e501b1853315f1dc94dc14929a0", "…": "as in the list" },
  "series": [ … ],
  "occurrences": [
    { "traceId": "4bf9…4736", "spanId": "0000000000000003", "startedAt": "2026-12-28T11:58:03Z",
      "message": "OrderServiceError: 503 Service Unavailable", "model": null,
      "traceName": "answer_ticket", "userRef": "user-42" }
  ]
}
```

`occurrences` are the 50 latest in the window. An error that did not happen in
it is `404 not_found`.

### Model metrics

| Parameter | Meaning |
|---|---|
| `from`, `to` | As for traces; the window applies to the minute each call started |
| `interval` | `1m`, `5m`, `15m`, `1h`, `6h` or `1d`; default: the finest with at most 200 points; at most 500 points |

```json
GET /v1/projects/0193…/metrics/models?from=2026-12-02T11:00:00Z&to=2026-12-02T12:00:00Z&interval=15m
{
  "from": "2026-12-02T11:00:00Z", "to": "2026-12-02T12:00:00Z", "interval": "15m",
  "totals": { "calls": 14, "errors": 1, "inputTokens": 14000, "outputTokens": 5000, "costUsd": 0.124,
              "cacheReadTokens": 6000, "cacheWriteTokens": 1000, "cacheSavedUsd": 0.0218,
              "avgMs": 964.29, "p50Ms": 663.98, "p95Ms": 1878.02,
              "streamedCalls": 9, "firstTokenP50Ms": 331.99, "firstTokenP95Ms": 663.98 },
  "series": [ { "at": "2026-12-02T11:00:00Z", "stats": { "calls": 5, "…": "…" } } ],
  "models": [
    { "provider": "anthropic", "model": "claude-opus-5-5", "totals": { "…": "…" }, "series": [ … ] },
    { "provider": "openai", "model": "gpt-4.1", "totals": { "…": "…" }, "series": [ … ] }
  ]
}
```

Only model calls (`llm` spans with a provider and model) are counted. Buckets
are aligned to UTC and only buckets with calls are listed. `models` holds the
100 costliest models; only the 8 costliest have a `series` (the others an empty
one). `p50Ms` and `p95Ms` come from latency histograms and are within about 9 %
of the exact value; `avgMs` is exact; they are `null` without calls.
`cacheReadTokens`, `cacheWriteTokens` and `cacheSavedUsd` add up what the
prompt cache read, wrote and saved (as for [one trace](#one-trace)); they are
`0` without cached calls.

`streamedCalls` counts the calls whose time to the first token is known, and
`firstTokenP50Ms` and `firstTokenP95Ms` are percentiles over those calls, as
exact as the latency ones; they are `null` when no call streamed.

### Privacy Shield metrics

What the SDK's Privacy Shield masked before the spans were sent
([decision 0025](../decisions/0025-privacy-shield-rollups.md)), read from hourly
counts. No value, placeholder, trace or user is stored with them, so none can
be returned.

| Parameter | Meaning |
|---|---|
| `from`, `to` | As for traces, but the default is the 7 days before `to`; the window applies to the hour each span started |
| `interval` | `1h`, `6h` or `1d`; default: the finest with at most 200 points; at most 500 points |

```json
GET /v1/projects/0193…/metrics/privacy
{
  "from": "2026-11-25T12:00:00Z", "to": "2026-12-02T12:00:00Z", "interval": "1h",
  "masked": 9,
  "kinds": [
    { "kind": "phone", "masked": 4, "spans": 1 },
    { "kind": "email", "masked": 3, "spans": 2 },
    { "kind": "card", "masked": 1, "spans": 1 },
    { "kind": "redact_failed", "masked": 1, "spans": 1 }
  ],
  "series": [
    { "at": "2026-12-02T10:00:00Z", "masked": 4, "kinds": { "card": 1, "email": 3 } },
    { "at": "2026-12-02T11:00:00Z", "masked": 5, "kinds": { "phone": 4, "redact_failed": 1 } }
  ],
  "spanNames": [
    { "name": "refund", "masked": 5, "kinds": { "phone": 4, "redact_failed": 1 } },
    { "name": "answer_ticket", "masked": 4, "kinds": { "email": 3, "card": 1 } }
  ]
}
```

`masked` counts values the SDK replaced and `spans` the spans in which it
replaced at least one. A kind is a built-in detector (`email`, `phone`, `card`,
`iban`, `secret`, `jwt`), the name of a custom pattern, or `redact_failed`:
strings the SDK dropped because the app's `redact` hook raised. `kinds` lists
the 64 most masked kinds. The series breaks out only the 8 most masked kinds,
and its `masked` is the bucket's total. `spanNames` lists the 10 span names
with the most masked values. Buckets are aligned to UTC, and only buckets
with masked values are listed.

### Feedback metrics

What people thought of the answers
([decision 0051](../decisions/0051-user-feedback.md)), sent by the app with
[`POST /v1/feedback`](ingest.md#user-feedback).

| Parameter | Meaning |
|---|---|
| `from`, `to` | As for traces, but the default is the 7 days before `to`; the window applies to the trace start, not to when it was rated |
| `interval` | `1h`, `6h` or `1d`; default: the finest with at most 200 points; at most 500 points |

```json
GET /v1/projects/0193…/metrics/feedback?interval=1d
{
  "from": "2026-11-25T12:00:00Z", "to": "2026-12-02T12:00:00Z", "interval": "1d",
  "up": 2, "down": 1, "comments": 2,
  "series": [
    { "at": "2026-12-01T00:00:00Z", "up": 0, "down": 1 },
    { "at": "2026-12-02T00:00:00Z", "up": 2, "down": 0 }
  ]
}
```

`comments` counts the ratings that came with one; `feedback=comment` lists their
traces. Buckets are aligned to UTC, and only buckets with ratings are listed.

### Prompt versions

Which prompt template, and which version of it, made each model call
([decision 0048](../decisions/0048-prompt-versions.md)). The SDKs set the
OpenTelemetry attributes `gen_ai.prompt.name` and `gen_ai.prompt.version` on
model calls made inside a prompt block; Pulse keeps them on the span, counts
the calls per hour, version and model, and copies them onto the evaluators'
verdicts. The name is 1–128 characters and the version up to 64, or a whole
number (stored as its digits); other values are ignored.

| Parameter | Meaning |
|---|---|
| `from`, `to` | As for traces, but the default is the 7 days before `to`; the window applies to the hour each call started |
| `name` | `/prompts/versions` only, required: the prompt, exactly |
| `interval` | `/prompts/versions` only: `1h`, `6h` or `1d`; default: the finest with at most 200 points; at most 500 points |

```json
GET /v1/projects/0193…/prompts
{
  "from": "2026-11-25T12:00:00Z", "to": "2026-12-02T12:00:00Z",
  "prompts": [{
    "name": "answer_ticket", "calls": 5, "errors": 1, "costUsd": 0.024, "versionCount": 2,
    "versions": [
      { "version": "4", "calls": 3, "pricedCalls": 2, "errors": 1, "inputTokens": 3000, "outputTokens": 1500,
        "costUsd": 0.012, "costPerCallUsd": 0.006, "avgMs": 700, "p50Ms": 702.83, "p95Ms": 911.44,
        "models": ["gpt-4.1", "my-own-model"], "firstSeen": "2026-12-02T11:00:00Z", "lastSeen": "2026-12-02T11:00:00Z" },
      { "version": "3", "calls": 2, "…": "…" }
    ]
  }]
}
```

Prompts are listed most used first, at most 50; each with its 20 most recently
used versions, the latest first, and `versionCount` saying how many the window
had. Calls made without a version are one entry with `"version": null`.
`costUsd` covers the calls Pulse could price, and `costPerCallUsd` divides it
by `pricedCalls`, so a model without a price doesn't make a version look
cheaper; it is `null` when no call was priced. Percentiles come from merged
latency histograms, within about 9 % as for model metrics. `firstSeen` and `lastSeen` are the UTC
hours of the version's first and last call in the window.

```json
GET /v1/projects/0193…/prompts/versions?name=answer_ticket&interval=1d
{
  "from": "2026-11-25T12:00:00Z", "to": "2026-12-02T12:00:00Z", "interval": "1d",
  "prompt": { "name": "answer_ticket", "calls": 4, "…": "as in the list" },
  "series": [
    { "version": "4", "points": [
      { "at": "2026-12-02T00:00:00Z", "calls": 2, "errors": 0, "inputTokens": 2000, "outputTokens": 1000,
        "costUsd": 0.012, "costPerCallUsd": 0.006, "avgMs": 500, "p50Ms": 502.6, "p95Ms": 502.6 } ] },
    { "version": "3", "points": [ { "at": "2026-11-30T00:00:00Z", "calls": 2, "…": "…" } ] }
  ],
  "evals": [
    { "evaluatorId": "0193…", "name": "Mentions a refund", "kind": "rule",
      "versions": [ { "version": "3", "passed": 1, "checked": 2 }, { "version": "4", "passed": 2, "checked": 2 } ] }
  ],
  "ratings": [ { "version": "4", "up": 2, "down": 0 }, { "version": "3", "up": 1, "down": 1 } ]
}
```

`series` has one entry per listed version, in the same order, and only the
buckets with calls. `evals` gives each [evaluator's](#evaluators) passes and
checks per version over the calls that started in the window, under its
current name; a version an evaluator checked no call of is left out. `ratings`
counts the traces that people [rated](ingest.md#user-feedback) and that called
each version in the window, in the order of `series`; a trace that used two
versions counts for both, and a version nobody rated is left out. A prompt
with no calls in the window comes back with zero calls and empty lists.

### Model swap simulation

What the window's model calls would have cost on another model
([decision 0022](../decisions/0022-model-swap-simulator.md)): their recorded
token counts at the target's price today, next to what they cost.

| Parameter | Meaning |
|---|---|
| `targetProvider`, `targetModel` | Required. A model from `GET /v1/prices`; dated or prefixed ids are matched like at ingest |
| `sourceProvider`, `sourceModel` | Optional, together. Swap only this model's calls; without them, every model call |
| `from`, `to` | Window on the call start. Default: the 30 days before `to`. At most 31 days. |

```json
GET /v1/projects/0193…/simulations/model-swap?targetProvider=openai&targetModel=gpt-4.1-mini
{
  "from": "2026-11-05T12:00:00Z", "to": "2026-12-05T12:00:00Z",
  "target": { "provider": "openai", "model": "gpt-4.1-mini", "inputPerMTok": 0.4, "outputPerMTok": 1.6, "…": "as in GET /v1/prices" },
  "source": null,
  "totals": { "calls": 4, "inputTokens": 6500, "outputTokens": 1650, "cacheReadTokens": 0, "cacheWriteTokens": 0,
              "recordedCostUsd": 0.02528, "simulatedCostUsd": 0.00524 },
  "unpricedCalls": 1,
  "latency": {
    "recorded": { "calls": 5, "p50Ms": 1131.37, "p95Ms": 2000 },
    "target": { "calls": 1, "p50Ms": 304.44, "p95Ms": 304.44 }
  },
  "days": [ { "day": "2026-12-04", "calls": 2, "inputTokens": 3000, "outputTokens": 600, "recordedCostUsd": 0.011, "simulatedCostUsd": 0.00216 } ],
  "features": [ { "name": "summarize", "calls": 1, "…": "…" } ],
  "users": [ { "userRef": "user-2", "calls": 1, "…": "…" } ],
  "models": [ { "provider": "openai", "model": "gpt-4.1", "calls": 2, "…": "…", "unpricedCalls": 0 } ]
}
```

- **Only calls with a recorded cost are compared.** Calls to models without a
  price are counted in `unpricedCalls`, overall and per model, and left out of
  both costs.
- **Prompt cache:** `totals` and `models` count the input tokens read from and
  written to the cache. The target prices them at its own cache prices, as if
  it hit the cache as often, and every write at its default-lifetime price; a
  target without cache prices charges its input price
  ([decision 0042](../decisions/0042-prompt-cache-pricing.md)).
- **Days** are UTC days with calls, oldest first. `features` (trace names,
  `null` for unnamed traces) and `users` are the 10 costliest; calls without a
  user are not listed as one.
- **Latency:** `latency.recorded` covers the swapped calls (every model call,
  or the source model's). `latency.target` is what the target model took in
  this project and window, from latency histograms. Without such calls, its
  percentiles are `null`.
- **Errors:** a target without a price gives `400 validation_failed` on
  `targetModel`.

### Prices

```json
GET /v1/prices
{ "at": "2026-12-12T12:00:00Z",
  "models": [ { "provider": "anthropic", "model": "claude-haiku-5-5", "inputPerMTok": 0.1, "outputPerMTok": 0.5,
                "cacheReadPerMTok": 0.01, "cacheWritePerMTok": 0.125, "cacheWriteLongPerMTok": 0.2 }, … ] }
```

USD per million tokens, ordered by provider and model; any signed-in user may
read it. The cache prices are for input read from the prompt cache, written to
it at the provider's default lifetime (Anthropic 5 minutes, OpenAI 30 minutes)
and written at the longer one (1 hour, 12 hours). `null` means the input price
applies, or for `cacheWriteLongPerMTok` the write price.

### Export

```
GET /v1/projects/0193…/export?from=2026-11-01T00:00:00Z&to=2026-12-01T00:00:00Z&model=gpt-4.1
200  Content-Type: application/x-ndjson; charset=utf-8
     Content-Disposition: attachment; filename="pulse-support-bot-20261101T0000-20261201T0000.jsonl"
```

A project's traces as JSON Lines, one trace per line, oldest first
([decision 0031](../decisions/0031-trace-export.md)). Any member may export;
each export is recorded in the audit log as `data.exported`.

```json
{"traceId":"4bf9…","name":"answer_ticket","startedAt":"…","endedAt":"…","status":"error",
 "userRef":"user-42","sessionRef":null,"tags":["support"],"metadata":{"plan":"pro"},
 "spanCount":2,"errorCount":1,"inputTokens":1000,"outputTokens":500,"costUsd":0.006,
 "feedback":{"rating":"down","ratedAt":"…","comment":"It answered another question."},
 "spans":[{"spanId":"0000000000000001","parentSpanId":null,"kind":"agent","name":"answer_ticket", … },
          {"spanId":"0000000000000002","parentSpanId":"0000000000000001","kind":"llm","name":"chat.completions",
           "startedAt":"…","endedAt":"…","status":"error","errorMessage":"rate limited","provider":"openai",
           "model":"gpt-4.1-2025-04-14","inputTokens":1000,"outputTokens":500,"costUsd":0.006,
           "cacheReadTokens":null,"cacheWriteTokens":null,"cacheSavedUsd":null,"firstTokenMs":null,
           "attributes":{"temperature":0.2},"input":{…},"output":{…}}]}
```

Spans carry the same cache fields and `firstTokenMs` as [one trace](#one-trace). `feedback` is
`null` for a trace nobody rated.

| Parameter | |
|---|---|
| The [trace list's filters](#listing-traces) | `from`, `to`, `status`, `provider`, `model`, `prompt`, `promptVersion`, `user`, `session`, `name`, `tag`, `minDurationMs`, `minCostUsd`, `feedback`; at most 92 days |
| `content` | `false` leaves out each span's `input` and `output`, and the comment of its feedback. Default `true` |
| `cursor` | The `next` of an earlier export, to continue it |

- One request writes at most 10,000 traces. When more match, the last line is
  `{"next":"<cursor>"}`; pass it as `cursor` with the same parameters to go on.
- An empty window is an empty file.
- Requests from another site (`Sec-Fetch-Site: same-site` or `cross-site`) get
  `403 export_cross_site`. Each user may start 3 exports a minute (`429
  rate_limited`, with `Retry-After`).
- The file streams as it is read. A failure part-way closes the connection, and
  the file then ends without a final newline.

The Traces page's **Export** asks for the list's range and filters this way and
saves the file; the static demo builds the same lines in the browser.

### Ask Pulse with a model

With `Pulse:Ask:AnthropicApiKey` set, Claude turns an Ask Pulse question into
a query ([decision 0029](../decisions/0029-model-backed-ask.md)). The dashboard
then runs the query through the traces API like any other. Without a key,
questions are read by the dashboard's own rules.

```json
GET /v1/ask
{ "model": "claude-opus-5-5" }

POST /v1/projects/0193…/ask
{ "question": "slowest failed gpt-4.1-mini calls this week, by weekday" }
200
{
  "query": {
    "window": "7d", "status": "error", "provider": "openai", "model": "gpt-4.1-mini",
    "user": null, "session": null, "tags": [], "name": null,
    "minDurationMs": null, "minCostUsd": null, "feedback": null,
    "sort": "slowest", "answer": "list", "limit": 20
  },
  "unsupported": "by weekday",
  "model": "claude-opus-5-5"
}
```

- `GET /v1/ask` gives the model that reads questions, or `null`. Any
  signed-in user may read it.
- `POST` takes a `question` of 1 to 300 characters, without control
  characters. Members of the project's organisation may ask.
- Only the question and the provider/model names Pulse has prices for are
  sent to Anthropic, never trace content.
- `query` has the fields of an Ask Pulse query
  ([decision 0023](../decisions/0023-ask-pulse-typed-queries.md)), with their
  defaults filled in. `window` is `<n>m`, `<n>h` or `<n>d` back from now, up
  to 92 days, or `today`, `yesterday`, `this-week` or `last-week`. `answer`
  is `list` or `total`. `limit` is 1 to 100.
- `unsupported` names the part of the question no field can express, or is
  `null`.
- **Errors:**
  - `404 ask_model_off` when there is no key.
  - `429 rate_limited`, with `Retry-After`, past a user's or the instance's
    questions a minute.
  - `422 ask_model_declined` when the model declines the question.
  - `502 ask_model_failed` when the call fails or takes too long.
  - `502 ask_model_invalid` when the model's answer does not pass the
    allow-list of fields and limits.
  - In each of these cases the dashboard reads the question with its own
    rules instead.

## Live updates

A SignalR hub at `/hubs/live` tells the dashboard which traces just got new
spans, so it can read them at once instead of polling
([decision 0027](../decisions/0027-live-updates-over-signalr.md)). It takes the
session cookie like every dashboard route; the JavaScript client is
`@microsoft/signalr`, with WebSockets, Server-Sent Events or long polling.

| Call | Direction | Notes |
|---|---|---|
| `Watch(projectId)` | client → hub | Members only; anything else fails with `Project not found.` At most 4 projects per connection |
| `Unwatch(projectId)` | client → hub | |
| `traces(update)` | hub → client | At most once every 250 ms per project |

```json
{
  "projectId": "0193a7c2-…",
  "traces": [
    { "traceId": "4bf92f3577b34da6a3ce929d0e0e4736", "startedAt": "2026-12-06T12:00:00+00:00",
      "endedAt": "2026-12-06T12:00:02+00:00", "spans": 3, "errors": 1 }
  ],
  "more": 0
}
```

`traces` names the traces that got spans since the last update, newest first,
at most 100 (`more` counts the rest), with how many spans and errors were
stored. It carries no names, models, content or cost: read the traces through
the [traces list](#listing-traces) with your filters. A trace can appear in
several updates as its spans arrive.

- A browser may open the hub only from the dashboard's own origin
  (`Pulse:Auth:PublicUrl`): any other `Origin`, and any `Sec-Fetch-Site` of
  `same-site` or `cross-site`, is refused with
  [`live_cross_site`](#live_cross_site).
- A user holds at most 8 live connections per API instance.
- The hub closes every connection 10 minutes after it opened. Reconnect (the
  client's automatic reconnect does) and call `Watch` again; that checks the
  session and the membership anew.
- An update can be lost (on a restart, for example), so keep a slow poll as a
  safety net.

## Sessions and cookies

- `__Host-pulse-session`: `Secure`, `HttpOnly`, `SameSite=Lax`, `Path=/`. It
  holds a random token; the server stores only its SHA-256 hash.
- A session ends 7 days after it was last used or 30 days after sign-in,
  whichever comes first, and immediately on sign-out.
- Every sign-in issues a new token and deletes the one the browser sent.
- On a local `http://localhost` dashboard the session cookie is named
  `pulse-session` (Chrome refuses `__Host-` cookies over http) and is still
  `Secure`. Chrome, Edge and Firefox accept that on `localhost`; Safari does
  not, so use one of them or serve the dashboard over https.

## CSRF

Every `POST`, `PUT`, `PATCH` and `DELETE` must:

1. carry `X-CSRF-Token` with the token from `GET /auth/csrf`. It is derived
   from the session, so it works only with that session and changes at every
   sign-in; fetch it again after signing in. `GET /auth/csrf` itself needs a
   session (`401` otherwise), and
2. come from the dashboard itself: requests whose `Sec-Fetch-Site` is
   `same-site` or `cross-site` are refused, even with a valid token.

## Configuration

| Setting | Environment | Notes |
|---|---|---|
| `Pulse:Auth:PublicUrl` | `Pulse__Auth__PublicUrl` | The dashboard's origin, e.g. `https://pulse.example.com`. `http` only for `localhost`. |
| `Pulse:Auth:GitHub:ClientId` | `Pulse__Auth__GitHub__ClientId` | From a GitHub OAuth App. Without it, GitHub sign-in is off. |
| `Pulse:Auth:GitHub:ClientSecret` | `Pulse__Auth__GitHub__ClientSecret` | Never commit it. |
| `Pulse:Auth:GitHub:AuthorizationEndpoint`, `TokenEndpoint`, `UserInformationEndpoint` | `Pulse__Auth__GitHub__…` | Defaults to github.com; set for GitHub Enterprise Server |
| `Pulse:Auth:AllowedLogins` | `Pulse__Auth__AllowedLogins__0`, `__1`, … | Optional allow-list of GitHub logins |
| `Pulse:Ask:AnthropicApiKey` | `Pulse__Ask__AnthropicApiKey` | An Anthropic API key: Ask Pulse then reads questions with Claude. Questions (never trace content) are sent to Anthropic. Empty by default. Never commit it. |
| `Pulse:Ask:Model`, `Effort` | `Pulse__Ask__Model`, `Pulse__Ask__Effort` | `claude-opus-5-5` and `low` by default. Effort is `low`, `medium`, `high`, `xhigh` or `max`. |
| `Pulse:Ask:RefusalFallback` | `Pulse__Ask__RefusalFallback` | `true` by default: a question the model declines goes on to the API's default fallback model in the same request. |
| `Pulse:Ask:QuestionsPerMinute`, `InstanceQuestionsPerMinute` | `Pulse__Ask__…` | Questions a minute per user (10) and for the whole instance (120). |
| `Pulse:Ask:TimeoutSeconds` | `Pulse__Ask__TimeoutSeconds` | How long a question may take, retry included (30). |
| `Pulse:Replay:RunsPerMinute`, `InstanceRunsPerMinute` | `Pulse__Replay__…` | Replays a minute per project (10) and for the whole instance (60). |
| `Pulse:Replay:TimeoutSeconds` | `Pulse__Replay__TimeoutSeconds` | How long a replay, or a judge's grading, may take, from 5 to 300 (60). Set it on the workers too: they call the judges. |
| `Pulse:Alerts:AllowedNetworks` | `Pulse__Alerts__AllowedNetworks__0`, `__1`, … | Networks, in CIDR (`10.20.0.0/16`), that webhooks may reach although they are private, local or reserved: for receivers on your own network. Empty by default. Set the same list on the API and the workers. |

Register the OAuth App at GitHub → Settings → Developer settings → OAuth Apps
with the callback URL `{PublicUrl}/auth/github/callback`. The API refuses to
start with settings that would be unsafe (an `http` public address that is not
`localhost`, a path in the public address, a client id without a secret,
`http` GitHub endpoints).

## Errors

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem documents
with a stable `code`.

### not_signed_in

`401`: no session, or it expired or was signed out. Sign in again.

### forbidden

`403`: the user's role in the organisation does not allow the action.

### csrf_rejected

`403`: a state-changing request without a valid `X-CSRF-Token`, or sent from
another site.

### live_cross_site

`403`: a live connection opened from another site or origin than the
dashboard's.

### export_cross_site

`403`: an export requested from another site or origin than the dashboard's.

### not_found

`404`: the organisation, project, key, member, trace or span does not exist, or
the user is not a member of the organisation it belongs to. Malformed trace and
span ids are reported the same way.

### validation_failed

`400`: a field is missing or invalid. `errors` names the field:
`{"errors": {"slug": ["…"]}}`.

### slug_taken

`409`: another project in the organisation already uses this slug. Choose
another `slug`.

### user_not_found

`404`: no one with this GitHub login has signed in to this Pulse instance (or
the login now matches two accounts because one was renamed). Ask them to sign
in once, then add them again.

### already_member

`409`: the user is already a member of the organisation.

### last_owner

`409`: the change would leave the organisation without an owner. Make someone
else an owner first.

### limit_reached

`409`: one of the limits above is reached; for keys, revoke one first; for
alert rules, remove one first.

### rate_limited

`429`: too many tests of one alert rule in the last hour (the deliveries list
shows how the last ones went), too many Ask Pulse questions a minute, from
the user or the whole instance, too many replays a minute, from the project
or the whole instance, or more than 3 exports a minute (wait for
`Retry-After`).

### ingest_busy

`429`: the ingest stream is full, so retrying dead letters sent nothing. The
workers are behind; try again after `Retry-After`. Nothing was deleted.

### ask_model_off

`404`: no model reads Ask Pulse questions on this instance. Set
`Pulse:Ask:AnthropicApiKey`, or use the dashboard's own rules.

### ask_model_declined

`422`: the model declined the question. Ask about traces: their time, status,
model, user, session, tags, name, duration or cost.

### ask_model_failed

`502`: the call to the model failed or took too long.

### ask_model_invalid

`502`: the model's answer did not pass the allow-list of fields and limits, so
it was not used.

### replay_unsupported

`422`: the span's recorded prompt cannot be replayed: it holds images, files,
tool calls or tool results, it was stored truncated, or it is in a shape
Replay does not read. `detail` says which. Edit the prompt to replay it as
text.

### provider_key_missing

`409`: the project has no key for the provider. An owner adds one in the
project's settings.

### provider_key_unreadable

`409`: the stored key can no longer be decrypted, because Pulse's Data
Protection keys changed since it was saved. An owner sets it again.

### replay_failed

`502`, or `504` when the provider did not answer in time: the replay call
failed. `failure` says how (`key_rejected`, `refused`, `rate_limited`,
`timeout`, `network`, `unreadable`, `provider_error`); the provider's own
error text is never passed on.

### github_sign_in_disabled

`404`: `GET /auth/github` on an instance without a GitHub OAuth App.

## Response headers

Every API response carries `Cache-Control: no-store`,
`X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`,
`Content-Security-Policy: default-src 'none'; frame-ancestors 'none'` and
`Referrer-Policy: no-referrer`; `Strict-Transport-Security` when the public
address is `https`.
