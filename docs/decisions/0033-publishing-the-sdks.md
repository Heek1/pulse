# 0033. Publishing the SDKs with trusted publishing

- **Status:** accepted; npm releases are staged since
  [0040](0040-staged-npm-releases.md); the .NET SDK is published to NuGet the
  same way since [0046](0046-publishing-the-dotnet-sdk.md)
- **Date:** 2026-12-07

## Context

Both SDKs are ready to publish as `pulse-llm` (decision 0032). A registry token
stored in the repository's secrets would be the most valuable secret Pulse has:
anyone who could read it, or run code in a workflow that can, could publish a
release that every user installs. Both registries can instead trust a specific
workflow in a specific repository through OpenID Connect: PyPI calls it
trusted publishing, and npm added the same in 2025.

## Decision

- **A tag per SDK starts a release.** `python-sdk/v0.1.0` publishes the
  Python SDK, and `typescript-sdk/v0.1.0` publishes the TypeScript SDK. The
  two SDKs are versioned apart from each other and from the server. The
  workflow refuses a tag that does not match the package's own version.
- **No registry tokens.** `.github/workflows/publish-sdks.yml` asks GitHub for
  an OIDC token, and the registry exchanges it for a short-lived upload
  credential. That only works for this repository, this workflow file and the
  named environment. PyPI adds attestations and npm adds a provenance
  statement, so users can check where a release was built.
- **Building and publishing are separate jobs.** The build job installs the
  pinned tools, runs the full checks and packs the release, with read-only
  permissions. The publish job is the only one with `id-token: write`. It runs
  in the `pypi` or `npm` environment and only uploads the files the build job
  made, so no project code runs where a credential can be minted.
- **The environments are the brake.** The maintainer can require an approval on
  each environment, so a pushed tag waits for a click before anything leaves
  GitHub.

## Consequences

- Nothing is published until the maintainer registers the trusted publishers
  ([docs/RELEASING.md](../RELEASING.md)). PyPI accepts a pending publisher for
  a project that does not exist yet. npm may need the first version published
  by hand before a trusted publisher can be added to the package.
- The Python distribution is renamed from `pulse-sdk` to `pulse-llm`; the
  module stays `pulse`, so no code changes for users.
- Releasing the server itself (images, `v1.0.0`) is a separate tag and is not
  covered by this workflow.
