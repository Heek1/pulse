# Pulse — architecture

Pulse shows what the language models inside your product are doing: every call, what it cost, how long it took, which step of an agent failed, and when quality or spend changes.

This document describes the system as it should look at **v1.0**, and marks what belongs to the **MVP**.

---

## 1. Goals and non-goals

**Goals**
- Two lines of code to start sending data from any app (Python, TypeScript; .NET later).
- Ingest bursts of events without slowing the app that sends them, and without losing data when Pulse is under load.
- A dashboard that answers, in seconds: *what did this request do, what does each model cost me, what got slower or more expensive today?*
- Several teams (organizations) and projects in one installation, isolated from each other.
- Self-hostable with one `docker compose up`.

**Non-goals (for v1.0)**
- Being a general-purpose APM or log store. Pulse is about LLM calls and agent steps.
- Billions of events per day. The design keeps a path to that (section 9), but v1.0 targets a small team's traffic.
- Proxying model calls. The SDK observes calls the app already makes; Pulse is never in the request path.

---

## 2. System overview

```mermaid
flowchart LR
    subgraph App["Your app"]
        SDK["Pulse SDK<br/>(Python / TypeScript)"]
    end

    SDK -- "batched spans<br/>HTTPS + API key" --> ING["Ingest API<br/>ASP.NET Core"]
    ING -- "XADD" --> RS[("Redis Stream<br/>pulse:spans")]
    RS -- "consumer group" --> W["Workers<br/>.NET BackgroundService"]
    W -- "COPY batches" --> PG[("PostgreSQL<br/>partitioned by day")]
    W -- "rollups, alerts" --> PG
    W -- "PUBLISH live" --> PS[("Redis Pub/Sub")]
    PS --> HUB["Query API + SignalR hub"]
    PG --> HUB
    HUB --> WEB["Dashboard<br/>Next.js"]
    W -- "a sample of calls<br/>project's own key" --> LLM["Judge model"]
```

| Part | Responsibility | Tech |
|---|---|---|
| **SDK** | Wrap model clients and functions, build spans, batch and send them in the background | `pulse-llm` on PyPI (imported as `pulse`) and on npm |
| **Ingest API** | Authenticate the API key, validate and size-limit the batch, push to the stream, answer `202` fast | ASP.NET Core 10 minimal API |
| **Redis Stream** | Buffer between ingest and storage; absorbs bursts; lets workers fail and resume | Redis 7 Streams + consumer group |
| **Workers** | Price spans, write them in bulk, update rollups, check model calls and grade a sample with judges, evaluate alert rules, publish live events | .NET `BackgroundService`, Npgsql binary `COPY` |
| **PostgreSQL** | Source of truth: traces, spans, rollups, config | PostgreSQL 17, declarative partitioning |
| **Query API + SignalR** | Read endpoints for the dashboard, live stream of new spans per project | ASP.NET Core 10, SignalR |
| **Dashboard** | Live view, trace explorer, cost and latency, alerts, settings | Next.js, React, Canvas 2D (same visual language as heek1.github.io) |

Ingest and Query run in the same ASP.NET Core process in the MVP and can be split later; workers are a separate process from day one, so a slow database never blocks ingestion.

---

## 3. Data model

### Concepts
- **Trace** — one end-to-end operation in the app, such as "answer a support ticket". It has a tree of spans.
- **Span** — one step: a model call (`llm`), a tool call (`tool`), a vector search (`retrieval`), or a grouping step (`chain`, `agent`).
- Every span belongs to a trace; the trace row is created or updated by the worker when its spans arrive.

### Tables

```
organizations (id, name, created_at)
users         (id, email, name, avatar_url, created_at)
memberships   (org_id, user_id, role: owner|member)
projects      (id, org_id, name, slug, retention_days, created_at)
api_keys      (id, project_id, prefix, secret_hash, name, created_at, last_used_at, revoked_at)

traces  (project_id, retention_days, day, trace_id uuid, name, started_at, ended_at,
         status, user_ref, session_ref, tags text[], metadata jsonb,
         span_count, error_count, input_tokens, output_tokens, total_cost_usd)
         PARTITION BY LIST (retention_days) → PARTITION BY RANGE (day)

spans   (project_id, retention_days, day, trace_id uuid, span_id bigint,
         parent_span_id, kind, name, started_at, ended_at, duration_ms, status,
         error_message, provider, model, input_tokens, output_tokens, cost_usd,
         input jsonb, output jsonb, attributes jsonb,
         cache_read_tokens, cache_write_tokens, cache_saved_usd,              -- decision 0042
         prompt_name, prompt_version,                                         -- decision 0048
         first_token_ms,                                                      -- decision 0054
         error_fingerprint)                                                   -- decision 0055
         PARTITION BY LIST (retention_days) → PARTITION BY RANGE (day)

model_prices   (provider, model, valid_from, input_per_mtok, output_per_mtok,
                cache_read_per_mtok, cache_write_per_mtok,
                cache_write_long_per_mtok)                                   -- decision 0042
rollups_minute (project_id, bucket, provider, model, calls, errors,
                input_tokens, output_tokens, cost_usd, duration_ms_sum,
                latency_histogram int[],
                cache_read_tokens, cache_write_tokens, cache_saved_usd,
                first_token_histogram int[])                                 -- decision 0054
privacy_rollups_hour (project_id, bucket, kind, span_name, masked, spans)   -- counts only, decision 0025
prompt_rollups_hour (project_id, bucket, prompt_name, prompt_version, model, calls,
                priced_calls, errors, input_tokens, output_tokens, cost_usd,
                duration_ms_sum, latency_histogram int[])                    -- decision 0048
budgets        (project_id, monthly_usd, daily_usd, policy: warn|downgrade|block,
                downgrades jsonb, updated_at)                                -- decision 0026
alert_rules    (id, project_id, name, metric, comparison, threshold, window_minutes,
                webhook_url, secret_protected, enabled, state, last_value, evaluated_at)
alert_events   (id, rule_id, fired_at, fired_value, resolved_at, resolved_value)   -- decision 0028
alert_deliveries (id, rule_id, event_id, kind, body, status, attempts,
                next_attempt_at, last_status_code, last_error)                     -- the webhook outbox
evaluators     (id, project_id, name, kind: rule|judge, rule, value, span_name, model,
                criterion, judge_provider, judge_model, sample_percent, daily_limit,
                enabled, last_error, last_error_at, created_at, updated_at)   -- decision 0044
eval_queue     (evaluator_id, trace_id, span_id, project_id, retention_days, day,
                enqueued_at, next_attempt_at, attempts)                      -- calls waiting for a judge
evaluator_usage (evaluator_id, day, calls, input_tokens, output_tokens, cost_usd, unpriced)
eval_results   (project_id, retention_days, day, evaluator_id, trace_id, span_id,
                span_name, model, started_at, passed, reason, evaluated_at,
                prompt_name, prompt_version)
               PARTITION BY LIST (retention_days) → PARTITION BY RANGE (day)
trace_feedback (project_id, trace_id, retention_days, day, rating: up|down,
                comment, rated_at)                                           -- decision 0051
```

### Decisions
- **Retention classes × daily partitions** on `traces`, `spans` and `eval_results` ([decision 0008](decisions/0008-telemetry-storage-layout.md)): each allowed retention (1, 7, 30, 90 days) is a list partition, sub-partitioned by `day` — the UTC day a trace was first received, assigned once per trace so a trace and its spans share a partition. Retention is "drop old partitions", which is instant, instead of a slow `DELETE`, and it works per project. Queries are always time-bounded, so Postgres prunes partitions.
- **User feedback** is one row per rated trace in a plain table. It carries the storage day and retention of its trace, so the hourly maintenance deletes the two together ([decision 0051](decisions/0051-user-feedback.md)).
- **Indexes:** primary keys lead with `(project_id, trace_id)` for opening a trace, `(project_id, started_at DESC)` for lists, GIN on `tags`, BRIN on rollup buckets, and a partial index on the spans that name a prompt.
- **Idempotency:** the primary key `(project_id, trace_id, span_id, day, retention_days)` plus `ON CONFLICT DO NOTHING` (via a staging table for `COPY`); trace and rollup increments are computed only from rows actually inserted, so SDK retries never create duplicates or double-count cost.
- **Mergeable latency:** rollups keep a log-bucketed latency histogram per minute instead of p50/p95, because percentiles of separate batches cannot be combined; percentiles are computed when read.
- **Schema changes** run as a one-shot `migrate` command (EF Core migrations for configuration tables, hand-written SQL for partitioned tables), which also creates partitions and loads model prices; the worker maintains partitions hourly.
- **Big payloads:** `input`/`output` are truncated to 32 KB per span by default; storing content can be switched off per project for privacy.
- **Money as `numeric(14,8)`**, never floats. Cost is computed by the worker from `model_prices`, so a price change never rewrites history.
- **Rollups** per minute feed every chart; the dashboard never scans raw spans for a 30-day graph.

---

## 4. Ingestion path

```mermaid
sequenceDiagram
    participant App as App + SDK
    participant API as Ingest API
    participant R as Redis Stream
    participant W as Worker
    participant DB as PostgreSQL

    App->>App: span finished → in-memory queue
    App->>API: POST /v1/spans (batch ≤ 500 spans or 1 MB, gzip)
    API->>API: key → project (cached 60 s), validate schema, rate limit
    API->>R: XADD pulse:spans (one entry per batch)
    API-->>App: 202 Accepted {accepted: n}
    W->>R: XREADGROUP (count 50, block 1 s)
    W->>W: price spans, build trace updates
    W->>DB: COPY into staging → INSERT … ON CONFLICT DO NOTHING
    W->>DB: upsert traces, rollups_minute, privacy_rollups_hour, prompt_rollups_hour
    W->>DB: check new model calls with rule evaluators → eval_results
    W->>DB: queue each judge's sample of them → eval_queue
    W->>R: XACK
    W-->>W: evaluate alert rules, PUBLISH live events
```

- **Fast acknowledgement:** the API never touches PostgreSQL on the hot path; target p99 under 20 ms (measured: 2.6 ms at 10,000 spans per second, [load test](LOAD-TEST.md)).
- **Backpressure:** if the stream grows past a limit, the API answers `429` with `Retry-After`; the SDK keeps the batch and backs off. Nothing is dropped silently.
- **Crash safety:** an entry is acknowledged only after it is committed. If a worker dies, pending entries are claimed by another worker (`XAUTOCLAIM`).
- **Poison messages:** a failing batch is retried entry by entry; an entry that fails three times *because of its data* becomes a dead letter of its project in PostgreSQL, with the error, for the project's retention and at most 7 days; members see it in the project's settings and owners retry or delete it ([decision 0041](decisions/0041-dead-letters-per-project.md)). Connectivity failures are never counted, so an outage delays data but never dead-letters it ([decision 0012](decisions/0012-worker-reliability.md)).
- **Budget Guard:** every 30 seconds the worker evaluates each project's budget from `rollups_minute` and writes the guard state to Redis (`pulse:guard:<project>`, expiring after two minutes). The SDK reads it with `GET /v1/guard` in the background, which reads only Redis, and fails open when Pulse cannot be reached ([decision 0026](decisions/0026-budget-guard.md)).
- **Alerts:** every 30 seconds the workers evaluate each enabled alert rule (error rate, cost, p95 latency or calls over its window of `rollups_minute`), sharing the rules with `FOR UPDATE SKIP LOCKED`. A rule that starts or stops breaching writes its event and a webhook delivery in one transaction; a delivery loop sends the outbox, signed with HMAC-SHA256, through a client that refuses private, loopback and link-local addresses after resolving the host, and retries on a fixed schedule ([decision 0028](decisions/0028-alerts-with-signed-webhooks.md)).
- **Evals:** the transaction that stores a batch also checks the model calls it inserted against their project's enabled rule evaluators (contains, does not contain, matches a pattern on .NET's non-backtracking engine, is JSON, at most a length) and writes a pass or a fail with a reason per call. A retried batch inserts no span twice, so nothing is checked twice; results that cannot be written are dropped behind a savepoint, never the spans. The worker caches evaluators for 30 seconds. A judge grades a sample of new calls (1 to 100 %, decided by the span and the evaluator, so a retried batch samples the same calls) with the provider and model an owner picked and the project's own key: the writer queues the sample in the same transaction, within what is left of the judge's daily limit, and a worker loop claims queued calls with `FOR UPDATE SKIP LOCKED` and a lease, counts each call against the limit before making it, and stores the verdict with the tokens and cost it took. Grading calls go through Replay's fenced client and are not recorded as spans ([decision 0044](decisions/0044-evals.md)).
- **OpenTelemetry (v1.0):** `POST /v1/traces` accepts OTLP/HTTP (protobuf or JSON) and maps the GenAI semantic conventions to Pulse spans, so apps already instrumented with OpenTelemetry can send to Pulse without the SDK. Spans are validated one by one and answered with OTLP partial success ([decision 0030](decisions/0030-otlp-ingest.md)). OTLP over gRPC (`TraceService/Export`) is served on a second, HTTP/2-only port, 4317, through the same keys, limits and queue; Pulse writes the gRPC framing itself rather than taking a gRPC library ([decision 0043](decisions/0043-otlp-over-grpc.md)).

---

## 5. SDK design

```python
import pulse
pulse.init(api_key="pk_...")          # reads PULSE_API_KEY if omitted

client = pulse.wrap(OpenAI())          # also Anthropic, Gemini

@pulse.trace(name="answer_ticket")
def answer(ticket):
    docs = search(ticket)              # @pulse.span(kind="retrieval")
    return client.chat.completions.create(...)
```

- **Frameworks:** LangChain, LangGraph and the Vercel AI SDK make the model calls themselves, so there is no client to wrap. `pulse.langchain.instrument()`, `langchainHandler()` and `pulseTelemetry()` listen to what they report and record it with the same masking and nesting ([decision 0056](decisions/0056-frameworks.md)).
- **Never breaks the app:** every SDK error is caught and logged; if Pulse is down, the app runs exactly as before.
- **Background sender:** a thread (Python) or timer (TypeScript) flushes every 2 s or 100 spans, gzip, with retries and jitter; `atexit`/`beforeExit` flush on shutdown.
- **Context propagation:** `contextvars` (Python) and `AsyncLocalStorage` (Node) keep the parent span across `await`, so agent steps nest correctly.
- **Privacy:** Privacy Shield (on by default) replaces emails, phone numbers, IBANs, card numbers, API keys, JWTs and custom patterns with deterministic HMAC placeholders before data leaves the app; a `redact` hook handles anything else, and `capture_content=False` sends only metadata (decision 0014).
- **Sampling:** `sample_rate=0.1` keeps 10 % of traces, decided once per trace.

---

## 6. Read path and real time

- **REST** (`/v1/projects/{id}/…`): traces list with filters (time, status, model, tag, user), one trace with its span tree, metrics from rollups, alert rules, API keys.
- **Cursor pagination** on `(started_at, trace_id)`, never `OFFSET`; typed filters, always time-bounded; percentiles from merged rollup histograms ([decision 0017](decisions/0017-query-api-for-traces-and-metrics.md)).
- **SignalR hub** `/hubs/live`: a dashboard joins a project group; workers publish compact "traces got new spans" announcements through Redis Pub/Sub, and every API instance merges them per project and forwards them to its connected clients at most four times a second. The dashboard then reads the newest traces through the query API, so a burst never freezes the browser ([decision 0027](decisions/0027-live-updates-over-signalr.md)).

---

## 7. Dashboard

Same visual language as heek1.github.io: dark background, green accent, dot-matrix motifs, Bricolage Grotesque, Figtree and JetBrains Mono.

| Page | What it shows |
|---|---|
| **Live** | The signature view: requests stream across a dot field as they happen, coloured by model, red when they fail. Click a dot to open the trace. |
| **Traces** | Filterable table; opening a trace shows a **waterfall** of spans, with prompts, outputs, tokens and cost for each step. |
| **Sessions** | The traces of one conversation as one row: length, failures, tokens and cost; opening a session shows what was asked and answered, trace by trace. |
| **Users** | What each person's traces add up to: cost, failures, sessions and ratings, the costliest first; a row opens the user's traces. |
| **Models** | Cost and latency per provider and model over time, p50/p95, error rate, cost per user or session. |
| **Alerts** | Rules such as "cost per hour > $5" or "error rate > 3 % for 10 min", and their history. |
| **Settings** | Projects, API keys (shown once), retention, members. |

Sign-in with GitHub (OAuth with PKCE, no scopes) and server-side sessions in PostgreSQL behind a `__Host-` cookie; the browser reaches the API through the dashboard's origin, and every state-changing request needs a session-bound CSRF token and same-origin Fetch Metadata ([decision 0015](decisions/0015-dashboard-sign-in-and-sessions.md), [dashboard API](api/dashboard.md)).

The dashboard's server forwards `/auth/*` and `/v1/*` to the API at run time, sends every page with a per-request nonce Content-Security-Policy, and keeps pages behind a `PulseApi` interface so the static demo can swap in bundled data ([decision 0018](decisions/0018-dashboard-foundation.md)).

---

## 8. Security and multi-tenancy

- **API keys:** `pk_<prefix>_<secret>`; only the prefix and an Argon2id hash are stored; a key is shown once, can be revoked, and records `last_used_at`.
- **Isolation:** every query is scoped by `project_id`, resolved from the key or the signed-in user's membership; an integration test suite tries to read across projects and must fail.
- **Rate limits** per key (token bucket in Redis) and request size limits.
- **Secrets** only from environment variables; nothing in the repository.
- **Outbound requests** (alert webhooks) leave from the workers only, over HTTPS, to addresses checked after DNS resolution, with no proxy or redirects, short timeouts and the response body never read; each is signed with its rule's own secret ([decision 0028](decisions/0028-alerts-with-signed-webhooks.md)).
- **Data retention** per project, enforced by dropping partitions daily.
- Pulse reports its own traces and metrics over OTLP when an endpoint is set, to any OpenTelemetry backend or to a Pulse project; its exporter's requests are not traced, and the worker stores spans without tracing it, so self-observation cannot feed itself ([decision 0034](decisions/0034-pulse-observing-itself.md), [docs/OBSERVING-PULSE.md](OBSERVING-PULSE.md)).

---

## 9. Scaling path

The MVP runs on one API process, one worker, one Postgres and one Redis. When traffic grows, in this order:

1. More worker replicas (the consumer group already shares the work).
2. Separate ingest and query processes; ingest scales horizontally behind a load balancer.
3. Store `input`/`output` in object storage (S3-compatible) instead of `jsonb`.
4. Move spans and rollups to ClickHouse if analytical queries on raw spans become the bottleneck; Postgres keeps configuration and auth.

Each step is behind an interface in `Pulse.Core`, so it does not touch the API contract or the SDKs.

---

## 10. Repository layout

```
pulse/
├── src/
│   ├── Pulse.Api/          # ingest + query endpoints, SignalR hub, auth
│   ├── Pulse.Worker/       # stream consumers, pricing, rollups, alerts (+ /healthz, /readyz)
│   ├── Pulse.Core/         # domain model, pricing, interfaces
│   ├── Pulse.Data/         # PostgreSQL: EF Core (config tables), Npgsql COPY, migrations, partitions;
│   │                       # Redis: ingest stream, pub/sub, rate-limit buckets
│   └── Pulse.Hosting/      # shared hosting: health endpoints, container probe, logging, hardening
├── tests/
│   ├── Pulse.UnitTests/
│   └── Pulse.IntegrationTests/   # Testcontainers: real Postgres + Redis
│                                 # (layout decisions: docs/decisions/0004)
├── sdk/
│   ├── python/             # pulse-llm (PyPI)
│   └── typescript/         # pulse-llm (npm)
├── web/                    # Next.js dashboard
├── deploy/
│   ├── docker-compose.yml  # api, worker, postgres, redis, web
│   └── render.yaml         # demo deployment
├── examples/               # the traffic simulator, agents on LangGraph and the AI SDK
└── docs/
    ├── ARCHITECTURE.md
    └── decisions/          # one short record per important decision
```

**CI (GitHub Actions):** build and test .NET with Testcontainers, test both SDKs, lint and build the dashboard, CodeQL, coverage badge. **Releases** publish the SDKs to PyPI and npm from tags.

---

## 11. Tech choices

| Choice | Why | Alternative kept in mind |
|---|---|---|
| ASP.NET Core 10 for API and workers | Your strongest stack; fast, good for streaming and background work | Go for ingest only, if it ever becomes a hotspot |
| PostgreSQL with partitions | One database for config and events; enough for v1.0 | ClickHouse for events at large scale |
| Redis Streams | Durable buffer with consumer groups and replays, plus Pub/Sub for live, in one service | Kafka / NATS JetStream at larger scale |
| Npgsql binary `COPY` | Tens of thousands of rows per second from one worker | Batched `INSERT` (simpler, slower) |
| SignalR | First-class in .NET, handles reconnects and scale-out via Redis | Server-Sent Events |
| Next.js dashboard | Same stack as the portfolio, so the design system carries over | — |
| Testcontainers | Integration tests against real Postgres and Redis, in CI | In-memory fakes (miss real bugs) |

---

## 12. Milestones

### MVP (about 2–3 weeks)
1. Repository, CI, `docker compose` with Postgres and Redis; health endpoints.
2. Data model and migrations, partitions created ahead by a scheduled job.
3. `POST /v1/spans` → Redis Stream → worker → Postgres, with idempotency and pricing.
4. Python SDK: `init`, `trace`, `span`, `wrap(OpenAI | Anthropic | Gemini)`, background sender.
5. Dashboard: sign-in, project and API key, traces list, trace waterfall, cost and latency per model.
6. ProofFit sends its traces to Pulse; a public demo project with real data.

### v1.0
- Live view over SignalR; alerts with email or webhook; TypeScript SDK.
- Multi-org, roles, retention; dead-letter view; Pulse observing itself.
- Demo deployment, SDKs published to PyPI and npm, docs site (built from
  this repository's Markdown at heek1.github.io/pulse/docs,
  [decision 0047](decisions/0047-docs-site.md)).

### After 1.0
- Evals: rules and model judges grade replies as they are stored ([decision 0044](decisions/0044-evals.md)).
- Prompt versions: the SDKs mark each model call with its prompt and version, and the Prompts page sets versions side by side, pass rates included ([decision 0048](decisions/0048-prompt-versions.md)).
- Sessions: the traces that share a `session_ref` are listed as one, with totals and filters, and read as a conversation ([decision 0049](decisions/0049-sessions.md)).
- Docs search: the docs site finds the section that answers a question, from an index written with the pages and searched in the browser ([decision 0050](decisions/0050-docs-search.md)).
- User feedback: an app sends what a person thought of an answer, up or down with a comment, and Pulse keeps it with the trace ([decision 0051](decisions/0051-user-feedback.md)).

- Users: the traces that share a `user_ref` are listed as one, the costliest first, with totals that say how uneven the bill is ([decision 0052](decisions/0052-users.md)).

### Later
- .NET SDK: traces, spans, the sender, Privacy Shield, recording model calls through `HttpClient` and Budget Guard are in ([decision 0045](decisions/0045-dotnet-sdk.md)), and so is its release workflow; version 0.1.0 goes to NuGet once the maintainer's nuget.org account is set up ([decision 0046](decisions/0046-publishing-the-dotnet-sdk.md)).
- Object storage for payloads; ClickHouse path.

---

## 13. Risks

| Risk | Mitigation |
|---|---|
| Scope grows before anything ships | Strict MVP list above; everything else waits for v1.0 |
| Free hosting sleeps or limits connections | Demo uses managed Postgres and Redis free tiers; ingest answers 202 even while workers wake up |
| Storing prompts leaks private data | Content capture off by default in the demo, redaction hook, per-project retention |
| Provider SDKs change their APIs | Wrappers are thin and tested against recorded responses; the generic `@pulse.span` always works |
