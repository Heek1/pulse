# 0004. Service layout and health probes

- **Status:** accepted
- **Date:** 2026-12-02

## Context

`docs/ARCHITECTURE.md` lists four projects: `Pulse.Api`, `Pulse.Worker`,
`Pulse.Core` and `Pulse.Data`. Building the skeleton raised three questions it
does not answer: where hosting plumbing shared by both processes lives, where
the Redis adapters live, and how a background worker is health-checked.

## Decision

1. **`Pulse.Hosting`** (new) holds what every Pulse process does the same way:
   health endpoint mapping and the JSON response writer, the container probe,
   structured logging, server hardening, and later OpenTelemetry and security
   headers. It has no domain logic and does not reference `Pulse.Data`.
2. **`Pulse.Data` owns both data stores**: PostgreSQL (EF Core for
   configuration tables, Npgsql `COPY`, migrations, partitions) *and* Redis
   (ingest stream, pub/sub, rate-limit buckets). The Redis stream is the durable
   buffer in front of PostgreSQL, so it is data infrastructure, not hosting.
3. **The worker runs on a minimal web host** that serves only `/healthz` and
   `/readyz` (port 8080 in its container). Orchestrators, Docker and load
   balancers all speak HTTP probes; a file- or exec-based heartbeat would be
   bespoke.
4. **Liveness and readiness are separate.** `/healthz` runs no dependency checks;
   `/readyz` runs every check tagged `ready` (PostgreSQL `SELECT 1`, Redis `PING`,
   3 s timeout each). A database outage therefore takes instances out of
   rotation without making an orchestrator restart them in a loop.
5. **Health responses are minimal and unauthenticated-safe:** overall status,
   per-check status and durations only. Descriptions and exceptions are never
   returned (they can carry host names or driver messages); the health-check
   service logs them server-side.
6. **Distroless images probe themselves:** `dotnet Pulse.Api.dll --probe
   http://127.0.0.1:8080/readyz`. The probe accepts only plain HTTP to a loopback
   address and exits `0`/`1`, or `64` for bad arguments (Docker reserves `2`).
7. **Configuration is validated at start-up**, not on first use: a missing
   `ConnectionStrings__Postgres` or `ConnectionStrings__Redis` stops the process
   with a message naming the variable. Redis is connected with
   `abortConnect=false`, so the process starts during a Redis outage and
   reconnects in the background while readiness reports the outage.

## Consequences

- One more project, but the API and worker `Program.cs` files stay a few lines
  long and identical in shape.
- The worker carries the ASP.NET Core shared framework (it would for SignalR
  scale-out and metrics anyway).
- Container images need no shell or curl, which keeps them distroless.
