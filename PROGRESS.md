# Progress

## Status for Vlad

- **Milestone 0 (фундамент) завершено.** Репозиторій https://github.com/Heek1/pulse: .NET 10 рішення (API, воркер), `/healthz` і `/readyz`, 43 тести з реальними Postgres і Redis (Testcontainers), покриття 96 %, бейдж покриття працює.
- `docker compose up -d --build` піднімає весь стек (Postgres, Redis, API, воркер) у захищених контейнерах: без root, файлова система лише для читання, порти тільки на localhost.
- CI на кожен PR: збірка з warnings-as-errors, тести, поріг покриття 80 %, CodeQL, gitleaks, перевірка залежностей і ліцензій, smoke-тест Docker Compose.
- Далі: **Milestone 1** — модель даних і міграції, `POST /v1/spans` з API-ключами й лімітами, воркер, що пише спани в Postgres.
- Демо ще немає — воно з'явиться в Milestone 4.

## Current milestone

**Milestone 1 — Data path (MVP core)**

- [x] .NET SDK policy: `global.json` as a minimum, CI on the newest 10.0.4xx patch (replaces closed Dependabot #3)
- [x] `docs/THREAT-MODEL.md` v1 (STRIDE per component)
- [x] Data model and EF Core migrations; daily partitions on `traces`/`spans` with a maintenance job; `model_prices` with seed prices
- [x] API keys: `pk_<prefix>_<secret>` format, Argon2id (PHC), issue/revoke scoped to a project, authenticator with 60 s cache and shared verification, `last_used_at`
- [x] `POST /v1/spans`: API-key authentication handler, strict schema, limits (≤ 1 MB, ≤ 500 spans, gzip-bomb safe), rate limits (Redis token bucket, `429` + `Retry-After`, auth failures per IP), `XADD` to `pulse:spans`, backpressure
- [ ] Worker: consumer group, pricing, `COPY` via staging table, idempotency, trace upserts, minute rollups
- [ ] Worker reliability: dead-letter stream after 3 failures, `XAUTOCLAIM` recovery; Testcontainers tests for crash recovery and duplicates
- [ ] Tenant-isolation suite: cross-tenant reads and writes fail closed

## In flight

- PR `feat/ingest-api`: waiting for CI, then squash-merge.
- Next step after it merges: branch `feat/worker-consumer` → `SpanStreamConsumer` `BackgroundService` in the worker: consumer group on `{prefix}spans` (`XREADGROUP` count 50, block 1 s); per trace assign storage day + retention once via Redis `SET NX` (decision 0008); price LLM spans from `model_prices` (cached, `valid_from` ≤ `started_at`, numeric rounding to 8 dp); binary `COPY` into a temp staging table → `INSERT … ON CONFLICT DO NOTHING RETURNING` → trace upsert and `rollups_minute` upsert computed only from inserted rows (log-bucketed latency histogram, `pulse_merge_histograms`); `XACK` after commit; `XTRIM MINID` to the oldest pending id; Testcontainers tests for pricing, idempotency (same entry twice), trace aggregates across batches, rollup histogram merge.

## Done

- Ingest endpoint PR: `POST /v1/spans` with API-key authentication handler, per-key/per-IP/auth-failure token buckets in Redis, streaming 1 MiB limits (gzip-bomb safe), strict validation with JSON paths, truncation of large payloads, Lua append with backpressure, RFC 9457 errors with stable codes, `docs/api/ingest.md`; 174 tests (decision 0010).
- [#8](https://github.com/Heek1/pulse/pull/8) API keys: format, Argon2id hashing (PHC, OWASP parameters), issue/revoke scoped to a project, cached authenticator (decision 0009).

- [#7](https://github.com/Heek1/pulse/pull/7) Data model: EF Core configuration tables, `traces`/`spans` partitioned by retention class × day, mergeable latency-histogram rollups, `migrate` command + Compose one-shot, hourly partition maintenance, 27 seed prices; Docker build now honours `.editorconfig` (decision 0008).

- [#6](https://github.com/Heek1/pulse/pull/6) Threat model v1: assets, actors, trust boundaries, STRIDE for 9 components with mitigation status.

- [#5](https://github.com/Heek1/pulse/pull/5) .NET SDK floor policy (decision 0007); Dependabot #3 closed with the reasoning.

- [#4](https://github.com/Heek1/pulse/pull/4) Distroless images (one `Dockerfile`), Docker Compose stack with hardening, CI smoke test, Dependabot for images. **Milestone 0 complete.**
- [#2](https://github.com/Heek1/pulse/pull/2) .NET solution: `Pulse.Api`, `Pulse.Worker`, `Pulse.Core`, `Pulse.Data`, `Pulse.Hosting`; `/healthz` + `/readyz`; 43 unit and Testcontainers integration tests (96 % line coverage); CI with coverage gate and badge; CodeQL C#.
- [#1](https://github.com/Heek1/pulse/pull/1) CI security baseline: CodeQL, gitleaks, dependency review, actionlint, Dependabot.
- Bootstrap commit on `main` (the repository was empty, so no PR was possible): licence, docs, templates.

## Needs Vlad

- **Приватні звіти про вразливості** (бажано, 1 хвилина): GitHub → `Heek1/pulse` → *Settings* → *Code security* → *Private vulnerability reporting* → **Enable**. Тоді кнопка «Report a vulnerability» з `SECURITY.md` запрацює.

## Known issues

- On this development machine port 8080 is taken by another local service; run the stack with `PULSE_API_PORT=18080` (or set it in `.env`). Not a Pulse bug.
- Dependency review needed the repository's dependency graph; Dependabot alerts and security updates were enabled on the repository on 2026-12-02 to activate it.
