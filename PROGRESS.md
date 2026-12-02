# Progress

## Status for Vlad

- **Milestone 1 (шлях даних) у коді завершено.** Працює повністю: `POST /v1/spans` (API-ключі з Argon2id, ліміти, захист від gzip-бомб, rate limit у Redis) → Redis Stream → воркер → PostgreSQL з вартістю кожного виклику, агрегатами трейсів і похвилинними метриками. Перевірено на справжніх контейнерах.
- Надійність: упалий воркер — його роботу підхоплює інший; «отруйні» записи після 3 збоїв ідуть у dead-letter; збій бази даних ніколи не губить і не відкидає дані. Ізоляцію між проєктами перевіряє окремий набір тестів.
- Локально: `docker compose up -d --build`, потім `docker compose exec -T worker /app/pulse create-key` — і можна слати спани (приклад у README).
- 230 тестів, покриття ~95 %. Останні 3 PR чекають лише на GitHub Actions, у якого зараз **збій на боці GitHub** — змерджу, щойно відновиться.
- Далі: **Milestone 2 — Python SDK**.

## Current milestone

**Milestone 1 — Data path (MVP core)**

- [x] .NET SDK policy: `global.json` as a minimum, CI on the newest 10.0.4xx patch (replaces closed Dependabot #3)
- [x] `docs/THREAT-MODEL.md` v1 (STRIDE per component)
- [x] Data model and EF Core migrations; daily partitions on `traces`/`spans` with a maintenance job; `model_prices` with seed prices
- [x] API keys: `pk_<prefix>_<secret>` format, Argon2id (PHC), issue/revoke scoped to a project, authenticator with 60 s cache and shared verification, `last_used_at`
- [x] `POST /v1/spans`: API-key authentication handler, strict schema, limits (≤ 1 MB, ≤ 500 spans, gzip-bomb safe), rate limits (Redis token bucket, `429` + `Retry-After`, auth failures per IP), `XADD` to `pulse:spans`, backpressure
- [x] Worker: consumer group, pricing, `COPY` via staging table, idempotency, trace upserts, minute rollups
- [x] Worker reliability: dead-letter stream after 3 failures, `XAUTOCLAIM` recovery; Testcontainers tests for crash recovery and duplicates
- [x] Tenant-isolation suite: cross-tenant writes fail closed (reads come with the query API in M3)
- [x] `create-key` command for local use and demos; Compose smoke test sends a real span through the containers

## In flight

GitHub Actions had a **major outage** (2026-12-02 from ~16:30 UTC); runs stay queued. Three stacked branches are pushed and fully tested locally (230 tests, `dotnet format`, actionlint, gitleaks, real Compose end-to-end):

1. PR [#10](https://github.com/Heek1/pulse/pull/10) `feat/worker-consumer` — all CI jobs passed on `4be529b`; only GitHub's `CodeQL` summary check is queued (re-run 46925322438 queued too). **Next step:** when `gh pr checks 10` shows nothing pending, squash-merge (`gh pr merge 10 --squash --delete-branch`).
2. `feat/worker-reliability` (stacked on #10). After #10 merges: `git switch feat/worker-reliability && git rebase --onto main 4be529b && git push --force-with-lease`, open the PR (title "feat(worker): recover abandoned entries and dead-letter only real failures", body from decision 0012), wait for green, squash-merge.
3. `feat/tenant-isolation` (stacked on 2). After 2 merges: `git switch feat/tenant-isolation && git rebase --onto main abd4e81 && git push --force-with-lease`, open the PR ("feat: tenant-isolation suite, create-key command and an end-to-end Compose check"), wait for green (the Compose job now posts a real span), squash-merge. That completes Milestone 1.

4. Milestone 2 has started on branch `feat/python-sdk` (from `main`, independent of 1–3): commit `d6d171a` has the SDK core in `sdk/python` (config, ids, spans with `contextvars`, `trace`/`span` decorators and context managers, background `BatchExporter`); `ruff check` and `mypy --strict` pass. **Next steps there:** add `sdk/python/README.md` (the editable install fails without it), tests in `sdk/python/tests` (context propagation incl. `asyncio.gather`, decorators sync/async, error recording, sampling, `capture_content=False`, wire shape vs `docs/api/ingest.md`, exporter: batching, flush, gzip body, `Retry-After` on 429, no retry on 401, backoff on network errors, queue overflow, never raises — fake transport, no network), `requirements-dev.txt` pinned from a venv (`pytest==9.2.0`, `pytest-cov==7.1.0`, `ruff==0.17.6`, `mypy==2.4.1` + `pip freeze`), a `python-sdk` CI job (Python 3.11–3.13, `actions/setup-python@6d4fd22b20465ccc0f7354476588e8df7c9ca0e0 # v7.1.0`), CodeQL `python`, Dependabot `pip` for `/sdk/python`; then open the PR. Local venv: `sdk/python/.venv` (git-ignored).

Then the rest of Milestone 2 — Python SDK in `sdk/python` (`pulse-sdk`): `init`/`trace`/`span` with `contextvars`, background batching sender (2 s / 100 spans, gzip, retries with jitter honouring `Retry-After`, never raises into the app, `atexit` flush), sampling per trace, `wrap()` for OpenAI/Anthropic/Gemini clients tested against recorded responses, Privacy Shield masking with HMAC placeholders; CI job (pytest, ruff, mypy --strict, coverage) and CodeQL `python`.

## Done

- Tenant isolation (branch `feat/tenant-isolation`): adversarial write-path suite (key → only its project, same trace id in two projects stays separate, revocation and rate limits per project), `create-key` command (stdout carries only the key), Compose smoke test sends a real span; GSS negotiation disabled (distroless images have no Kerberos), EF Core logs at Warning; 230 tests.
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
