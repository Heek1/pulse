# 0006. Container images and the local stack

- **Status:** accepted
- **Date:** 2026-12-02

## Context

The brief asks for "minimal Docker images running as non-root with read-only
filesystems where possible", a stack that starts with one `docker compose up`,
and no secrets in the repository. A local stack still needs *some* database
password, and developers' machines often have common ports already taken.

## Decision

**Images**

- One root `Dockerfile` builds either service (`--build-arg PROJECT=…`):
  SDK image for a locked restore and publish, then the **chiseled (distroless)
  ASP.NET Core runtime** — no shell, no package manager, non-root user `1654`.
  Both base images are pinned by digest and updated by Dependabot.
- The published apphost is renamed to `/app/pulse`, giving every image the same
  `ENTRYPOINT` and `HEALTHCHECK` (`/app/pulse --probe …`, decision 0004) without
  a shell.
- Application files are owned by root and read-only (`0555`) inside the image.

**Compose**

- `deploy/docker-compose.yml` defines PostgreSQL 17, Redis 7 (append-only file,
  so the ingest stream survives restarts), the API and the worker; the root
  `compose.yaml` includes it so `docker compose up` works from the repository
  root.
- Pulse services run with `read_only: true`, a size-limited `tmpfs` for `/tmp`,
  `cap_drop: [ALL]` and `no-new-privileges`. They start only after PostgreSQL
  and Redis report healthy.
- **Every port is bound to `127.0.0.1`**, and each host port can be overridden
  (`PULSE_API_PORT`, `PULSE_WORKER_PORT`, `POSTGRES_PORT`, `REDIS_PORT`).
- **Credentials** default to the public placeholder `pulse-dev-password`, used
  only when `POSTGRES_PASSWORD` / `REDIS_PASSWORD` are not set (for example in a
  git-ignored `.env`, see `.env.example`). The placeholder is documented as
  such and is never valid outside a developer's loopback interface. The
  hardened production deployment (Milestone 4+) requires real values and does
  not fall back.

**CI** runs the stack on every pull request and asserts readiness, the
hardening (non-root, read-only, no capabilities, no `Server` header), and that a
database outage fails readiness but not liveness.

## Consequences

- `docker compose up -d --build` is the whole local setup; no `.env` is needed.
- The ASP.NET Core Data Protection key ring cannot be written to the read-only
  filesystem; it lives in memory until the dashboard needs persistent keys
  (Milestone 3), when it moves to PostgreSQL.
- Images are about 190 MB, dominated by the shared runtime. Trimming or
  native AOT can cut this later without changing the deployment shape.
