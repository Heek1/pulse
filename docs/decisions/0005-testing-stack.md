# 0005. Testing stack

- **Status:** accepted
- **Date:** 2026-12-02

## Context

The brief requires unit and integration tests with real PostgreSQL and Redis,
coverage of core logic ≥ 80 % with a badge, and only permissively licensed
dependencies. The .NET 10 SDK runs tests natively on Microsoft Testing Platform
(MTP), and xUnit v3's current releases target MTP v2.

## Decision

- **xUnit v3 on Microsoft Testing Platform.** `global.json` sets
  `"test": { "runner": "Microsoft.Testing.Platform" }`; test projects are
  executables. Assembly fixtures share one PostgreSQL and one Redis container
  across the integration test assembly.
- **Shouldly** (BSD-3-Clause) for assertions. FluentAssertions is avoided because
  version 8 moved to a commercial licence.
- **Testcontainers** for PostgreSQL and Redis, pinned to the same image versions
  as Docker Compose. No in-memory fakes of either store.
- **`WebApplicationFactory`** hosts the real `Program` of each service in memory.
  Both hosts use top-level statements, so the test project references them with
  `extern alias` (`api::Program`, `worker::Program`) instead of adding marker
  types to production code.
- **coverlet.MTP** collects Cobertura coverage; ReportGenerator (a pinned local
  dotnet tool) merges it, writes the job summary and the badge JSON. CI fails
  below 80 % line coverage.
- Every security-relevant assertion is checked by a mutation: the test must fail
  when the protection is removed (for example, health output leaking a
  description).

## Consequences

- `dotnet test` needs Docker running for the integration project; unit tests
  run anywhere.
- Coverage includes the hosts' `Program.cs` because integration tests execute
  them, which keeps the number honest rather than inflating it with
  exclusions.
