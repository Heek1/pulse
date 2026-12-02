# 0002. Target .NET 10 LTS, not .NET 11

- **Status:** accepted
- **Date:** 2026-12-02

## Context

The architecture specifies .NET 10 / ASP.NET Core 10. When work started
(December 2026), .NET 11 had just been released as a Standard Term Support
release (18 months of support), while .NET 10 is a Long Term Support release
(supported until November 2028). Some ecosystem packages (Npgsql 11, EF Core 11)
already have 11.x versions.

## Decision

Pulse targets `net10.0` and pins the .NET 10 SDK feature band in `global.json`
(`rollForward: latestFeature`). Framework-aligned packages (EF Core, Npgsql,
ASP.NET Core test host) are pinned to their latest **10.x** versions; packages
that are not tied to the framework version (Testcontainers, StackExchange.Redis,
xUnit) use their latest stable versions.

## Consequences

- Self-hosters get a runtime with the longest support window.
- Container base images are `mcr.microsoft.com/dotnet/*:10.0`.
- Moving to .NET 12 LTS (November 2027) is a planned, single-PR upgrade;
  Dependabot is configured to ignore major framework bumps until then.
