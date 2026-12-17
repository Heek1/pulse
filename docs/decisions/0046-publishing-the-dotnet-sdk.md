# 0046. Publishing the .NET SDK to NuGet

- **Status:** accepted
- **Date:** 2026-12-17

## Context

Decision 0045 publishes the .NET SDK as `Pulse.Llm` from `publish-sdks.yml`
with trusted publishing, once Privacy Shield, the handler and Budget Guard are
in. They are. nuget.org trusts a workflow the way PyPI and npm do (decision
0033). A policy on the maintainer's account names:

- the repository owner and the repository;
- the workflow file;
- optionally, an environment.

The `NuGet/login` action exchanges the job's OIDC token for an API key that
lasts an hour.

nuget.org differs from the other two registries in two ways:

- **No provenance.** It records none for a package. It also adds its own
  repository signature to every package it accepts, so the `.nupkg` users
  download is not byte for byte the one that was pushed.
- **No staging.** It has no staged releases like npm's (decision 0040).

## Decision

- **A `dotnet-sdk/vX.Y.Z` tag publishes `Pulse.Llm`.** The workflow refuses a
  tag that does not match `<Version>` in `Pulse.Llm.csproj`. The SDK's
  `User-Agent` reads the same value.
- **The same two jobs as the other SDKs.**
  - The build job is read-only. It restores in locked mode, checks
    formatting, builds with warnings as errors, runs the tests and packs.
  - The publish job runs in the `nuget` environment and runs no project code.
    It is the only job that can request an OIDC token.
- **A required reviewer on `nuget`.** NuGet has no staging, so the
  environment's approval is the step that lets a release out, as on PyPI. The
  environment accepts only `dotnet-sdk/v*` tags.
- **The policy's user is a secret of the environment.** `NuGet/login` needs
  the nuget.org username that created the policy. It is not a credential.
  NuGet recommends keeping it out of the workflow file and the logs, so it
  lives in the `NUGET_USER` secret of `nuget`.
- **A GitHub attestation stands in for provenance.** Before pushing, the
  publish job signs SLSA build provenance for the package, its symbols, and
  `Pulse.Llm.dll` taken from the package.
  - NuGet unpacks the assembly unchanged, so
    `gh attestation verify Pulse.Llm.dll --repo Heek1/pulse` checks the copy
    an application restored.
  - Nothing is pushed until the attestation is signed, so when sigstore
    refuses it, nothing is published.
- **Symbols and Source Link.**
  - A `.snupkg` goes to NuGet's symbol server.
  - Source Link maps the sources to the tagged commit on GitHub, with
    generated sources embedded.
  - A debugger therefore steps into exactly the code a release was built from.
- **Every pull request packs the SDK.** Package validation runs on each pack,
  so CI catches a package NuGet would refuse before a tag is pushed.
- **A re-run is safe.** The push uses `--skip-duplicate`, so re-running a job
  whose earlier attempt already pushed the version finishes instead of
  failing.

## Consequences

- **Nothing is published before the maintainer sets up NuGet.** That needs a
  nuget.org account, a trusted publishing policy and the `nuget` environment
  ([docs/RELEASING.md](../RELEASING.md)). A policy can allow new packages, so
  the first version goes through the workflow, not by hand as on npm.
- **A new policy may be only temporary.** nuget.org can mark it active for
  seven days, until a publish makes it permanent. A release within that
  window settles it, and the window can be restarted.
- **The README waits for the name.** It keeps the from-source instructions
  until the account and policy exist. The pull request that prepares the
  first release switches it to `dotnet add package Pulse.Llm`, so nobody is
  told to install a name Pulse does not own yet.
- **Package validation has no baseline yet.** Once 0.1.0 is out,
  `PackageValidationBaselineVersion` can compare each release's public API
  with the last one.
- **No retry when sigstore refuses the attestation.** The job fails instead
  of retrying, as the npm job would. Re-running it asks for the reviewer's
  approval again.
