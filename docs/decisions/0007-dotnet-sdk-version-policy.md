# 0007. .NET SDK version policy

- **Status:** accepted
- **Date:** 2026-12-02

## Context

Dependabot proposed raising `global.json` from SDK `10.0.401` to `10.0.404`. With
`rollForward: latestFeature`, `global.json` names the *lowest* acceptable SDK, so
bumping it would force every contributor (and every development machine) to
install the newest patch before the solution builds at all, while adding
nothing to reproducibility: the SDK patch does not change the produced
assemblies' runtime behaviour.

## Decision

- `global.json` is a **floor**: any 10.0 SDK at or above `10.0.401` in the 4xx
  feature band and later builds Pulse.
- **CI installs the newest 10.0.4xx patch** (`setup-dotnet` with
  `dotnet-version: 10.0.4xx`), so security fixes in the SDK reach CI without a
  pull request.
- **The Docker build image is pinned by digest** and updated by Dependabot's
  `docker` ecosystem; that is the build that produces shipped artefacts.
- Dependabot's `dotnet-sdk` ecosystem is not used. The floor is raised by hand
  only when Pulse starts to need a newer SDK feature.

## Consequences

- Contributors are not blocked by patch-level SDK releases.
- CI and container builds may use a newer patch than a contributor; lockfiles
  and central package versions keep the dependency graph identical.
