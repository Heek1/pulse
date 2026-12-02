# Progress

## Status for Vlad

- Почато **Milestone 0 (фундамент)**. Репозиторій `Heek1/pulse` створено: ліцензія MIT, README-каркас, шаблони issue/PR, `CONTRIBUTING.md`, `SECURITY.md`, записи рішень.
- Далі: CI-безпека (CodeQL, gitleaks, Dependabot), .NET-рішення з health-ендпоінтами й тестами, Docker Compose.
- Демо ще немає — воно з'явиться в Milestone 4.

## Current milestone

**Milestone 0 — Foundation**

- [x] Repository, licence, README skeleton, `PROGRESS.md`, `.editorconfig`, issue and PR templates, `CONTRIBUTING.md`, `SECURITY.md`
- [ ] CI security baseline: CodeQL, gitleaks, dependency review, Dependabot
- [ ] Solution layout from `docs/ARCHITECTURE.md`; health and readiness endpoints; unit and integration tests; .NET CI with coverage badge
- [ ] Dockerfiles and Docker Compose (Postgres, Redis, API, worker) with a CI smoke test

## In flight

- Bootstrap commit pushed directly to `main` (the repository was empty, so no PR was possible).
- Next step: branch `ci/security-baseline` → CodeQL (actions), gitleaks, dependency review, Dependabot.

## Done

- Bootstrap commit on `main`: licence, docs, templates.

## Needs Vlad

- **Приватні звіти про вразливості** (бажано, 1 хвилина): GitHub → `Heek1/pulse` → *Settings* → *Code security* → *Private vulnerability reporting* → **Enable**. Тоді кнопка «Report a vulnerability» з `SECURITY.md` запрацює.

## Known issues

- None yet.
