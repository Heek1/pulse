# Progress

## Status for Vlad

- **Milestone 0 (фундамент) завершено.** Репозиторій https://github.com/Heek1/pulse: .NET 10 рішення (API, воркер), `/healthz` і `/readyz`, 43 тести з реальними Postgres і Redis (Testcontainers), покриття 96 %, бейдж покриття працює.
- `docker compose up -d --build` піднімає весь стек (Postgres, Redis, API, воркер) у захищених контейнерах: без root, файлова система лише для читання, порти тільки на localhost.
- CI на кожен PR: збірка з warnings-as-errors, тести, поріг покриття 80 %, CodeQL, gitleaks, перевірка залежностей і ліцензій, smoke-тест Docker Compose.
- Далі: **Milestone 1** — модель даних і міграції, `POST /v1/spans` з API-ключами й лімітами, воркер, що пише спани в Postgres.
- Демо ще немає — воно з'явиться в Milestone 4.

## Current milestone

**Milestone 1 — Data path (MVP core)**

- [ ] .NET SDK policy: `global.json` as a minimum, CI on the newest 10.0.4xx patch (replaces closed Dependabot #3)
- [ ] `docs/THREAT-MODEL.md` v1 (STRIDE per component)
- [ ] Data model and EF Core migrations; daily partitions on `traces`/`spans` with a maintenance job; `model_prices` with seed prices
- [ ] `POST /v1/spans`: API-key auth (Argon2id, cached 60 s), strict schema, limits (≤ 1 MB, ≤ 500 spans, gzip-bomb safe), rate limits (Redis token bucket, `429` + `Retry-After`), `XADD` to `pulse:spans`, backpressure
- [ ] Worker: consumer group, pricing, `COPY` via staging table, idempotency, trace upserts, minute rollups
- [ ] Worker reliability: dead-letter stream after 3 failures, `XAUTOCLAIM` recovery; Testcontainers tests for crash recovery and duplicates
- [ ] Tenant-isolation suite: cross-tenant reads and writes fail closed

## In flight

- PR [#4](https://github.com/Heek1/pulse/pull/4) (`feat/docker-compose`): waiting for CI, then squash-merge.
- Next step after it merges: branch `chore/sdk-floor` → `global.json` stays `10.0.401` as a floor; `ci.yml` uses `setup-dotnet` with `dotnet-version: 10.0.4xx`; remove the `dotnet-sdk` Dependabot entry; short decision record. Then start the threat model.

## Done

- [#4](https://github.com/Heek1/pulse/pull/4) Distroless images (one `Dockerfile`), Docker Compose stack with hardening, CI smoke test, Dependabot for images. **Milestone 0 complete.**
- [#2](https://github.com/Heek1/pulse/pull/2) .NET solution: `Pulse.Api`, `Pulse.Worker`, `Pulse.Core`, `Pulse.Data`, `Pulse.Hosting`; `/healthz` + `/readyz`; 43 unit and Testcontainers integration tests (96 % line coverage); CI with coverage gate and badge; CodeQL C#.
- [#1](https://github.com/Heek1/pulse/pull/1) CI security baseline: CodeQL, gitleaks, dependency review, actionlint, Dependabot.
- Bootstrap commit on `main` (the repository was empty, so no PR was possible): licence, docs, templates.

## Needs Vlad

- **Приватні звіти про вразливості** (бажано, 1 хвилина): GitHub → `Heek1/pulse` → *Settings* → *Code security* → *Private vulnerability reporting* → **Enable**. Тоді кнопка «Report a vulnerability» з `SECURITY.md` запрацює.

## Known issues

- On this development machine port 8080 is taken by another local service; run the stack with `PULSE_API_PORT=18080` (or set it in `.env`). Not a Pulse bug.
- Dependency review needed the repository's dependency graph; Dependabot alerts and security updates were enabled on the repository on 2026-12-02 to activate it.
