# Progress

## Status for Vlad

- Почато **Milestone 0 (фундамент)**. Репозиторій `Heek1/pulse` створено: ліцензія MIT, README-каркас, шаблони issue/PR, `CONTRIBUTING.md`, `SECURITY.md`, записи рішень.
- Далі: CI-безпека (CodeQL, gitleaks, Dependabot), .NET-рішення з health-ендпоінтами й тестами, Docker Compose.
- Демо ще немає — воно з'явиться в Milestone 4.

## Current milestone

**Milestone 0 — Foundation**

- [x] Repository, licence, README skeleton, `PROGRESS.md`, `.editorconfig`, issue and PR templates, `CONTRIBUTING.md`, `SECURITY.md`
- [x] CI security baseline: CodeQL, gitleaks, dependency review, actionlint, Dependabot
- [x] Solution layout from `docs/ARCHITECTURE.md`; health and readiness endpoints; unit and integration tests; .NET CI with coverage badge
- [ ] Dockerfiles and Docker Compose (Postgres, Redis, API, worker) with a CI smoke test

## In flight

- Next step: branch `feat/docker-compose` → multi-stage Dockerfiles (distroless, non-root, read-only), `deploy/docker-compose.yml` + root `compose.yaml`, CI smoke test (`docker compose up --wait`, probe `/readyz`), Dependabot `docker`/`docker-compose`.

## Done

- [#2](https://github.com/Heek1/pulse/pull/2) .NET solution: `Pulse.Api`, `Pulse.Worker`, `Pulse.Core`, `Pulse.Data`, `Pulse.Hosting`; `/healthz` + `/readyz`; 43 unit and Testcontainers integration tests (95 % line coverage); CI with coverage gate and badge; CodeQL C#.

- [#1](https://github.com/Heek1/pulse/pull/1) CI security baseline: CodeQL, gitleaks, dependency review, actionlint, Dependabot.
- Bootstrap commit on `main` (the repository was empty, so no PR was possible): licence, docs, templates.

## Needs Vlad

- **Приватні звіти про вразливості** (бажано, 1 хвилина): GitHub → `Heek1/pulse` → *Settings* → *Code security* → *Private vulnerability reporting* → **Enable**. Тоді кнопка «Report a vulnerability» з `SECURITY.md` запрацює.

## Known issues

- None yet.
