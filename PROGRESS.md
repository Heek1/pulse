# Progress

## Status for Vlad

- **Milestone 0 завершено; Milestone 1 майже готовий.** Шлях даних працює від початку до кінця: `POST /v1/spans` (API-ключі з Argon2id, ліміти, захист від gzip-бомб, rate limit у Redis) → Redis Stream → воркер → PostgreSQL з вартістю кожного виклику, агрегатами трейсів і похвилинними метриками.
- Сховище: таблиці, розбиті на партиції за терміном зберігання й днем; видалення старих даних — це `DROP` партиції, а не повільний `DELETE`. Повторна доставка батчу нічого не дублює.
- 213 тестів (з реальними Postgres і Redis), покриття ~95 %; CI: CodeQL, gitleaks, перевірка залежностей, smoke-тест Docker Compose.
- Далі: надійність воркера (повтори, dead-letter), тести ізоляції між проєктами, потім Python SDK (Milestone 2).
- Демо ще немає — воно з'явиться в Milestone 4.

## Current milestone

**Milestone 1 — Data path (MVP core)**

- [x] .NET SDK policy: `global.json` as a minimum, CI on the newest 10.0.4xx patch (replaces closed Dependabot #3)
- [x] `docs/THREAT-MODEL.md` v1 (STRIDE per component)
- [x] Data model and EF Core migrations; daily partitions on `traces`/`spans` with a maintenance job; `model_prices` with seed prices
- [x] API keys: `pk_<prefix>_<secret>` format, Argon2id (PHC), issue/revoke scoped to a project, authenticator with 60 s cache and shared verification, `last_used_at`
- [x] `POST /v1/spans`: API-key authentication handler, strict schema, limits (≤ 1 MB, ≤ 500 spans, gzip-bomb safe), rate limits (Redis token bucket, `429` + `Retry-After`, auth failures per IP), `XADD` to `pulse:spans`, backpressure
- [x] Worker: consumer group, pricing, `COPY` via staging table, idempotency, trace upserts, minute rollups
- [x] Worker reliability: dead-letter stream after 3 failures, `XAUTOCLAIM` recovery; Testcontainers tests for crash recovery and duplicates
- [ ] Tenant-isolation suite: cross-tenant reads and writes fail closed

## In flight

- PR [#10](https://github.com/Heek1/pulse/pull/10) (`feat/worker-consumer`): build, tests, Compose smoke test, gitleaks and dependency review passed; only GitHub's CodeQL summary check is pending because **GitHub Actions had a major outage** (2026-12-02 ~16:30 UTC). Next step: when `gh pr checks 10` shows no pending check, squash-merge it.
- Branch `feat/worker-reliability` is stacked on `feat/worker-consumer` (committed locally/pushed). After #10 merges: `git rebase --onto main feat/worker-consumer feat/worker-reliability`, push with `--force-with-lease` (feature branch only), open the PR.
- Then: branch `feat/tenant-isolation` → adversarial integration suite: two projects with their own keys; key A can never write into project B (unknown fields rejected, stream entry carries A), spans/traces/rollups for A never show up under B's project id, revoking A's key never affects B, `ApiKeyIssuer.RevokeAsync` with B's id fails for A's key; plus a `create-key` worker command (dev/demo) and a Compose smoke step that sends a span through the real containers and waits for it in PostgreSQL.

## Done

- Worker reliability (branch `feat/worker-reliability`): `XAUTOCLAIM` takeover of abandoned entries, isolation of bad entries, failure counter that ignores transient errors, dead-letter after 3 data failures; 218 tests (decision 0012).
- Worker consumer PR: consumer group, per-trace storage day via Redis, price book with dated-id matching, binary `COPY` → staging → `INSERT … ON CONFLICT DO NOTHING RETURNING`, trace and rollup upserts from inserted rows only, on-demand partitions for backlogs, dead-letter for unreadable entries, `XACK`+`XDEL` after commit; end-to-end test API → worker → PostgreSQL; 213 tests (decision 0011).
- [#9](https://github.com/Heek1/pulse/pull/9) Ingest endpoint PR: `POST /v1/spans` with API-key authentication handler, per-key/per-IP/auth-failure token buckets in Redis, streaming 1 MiB limits (gzip-bomb safe), strict validation with JSON paths, truncation of large payloads, Lua append with backpressure, RFC 9457 errors with stable codes, `docs/api/ingest.md`; 174 tests (decision 0010).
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
