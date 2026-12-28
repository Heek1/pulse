# 0053. Publish container images with each release

- **Status:** accepted
- **Date:** 2026-12-28

## Context

Everyone who runs Pulse builds it. The first `docker compose up --build`
downloads the .NET SDK and Node.js, restores every package and compiles three
images. That takes minutes and gigabytes on the machine of someone who only
wants to look, and it is too much for a small server.

The images themselves are ready to share: distroless, unprivileged, with no
secrets and no settings inside (decision 0006).

## Decision

- **Three images on the GitHub Container Registry:** `ghcr.io/heek1/pulse-api`,
  `pulse-worker` and `pulse-web`. The registry belongs to the repository's own
  GitHub account, so there is no other account and no token to keep: the
  workflow pushes with the token GitHub gives the job.
- **A release tag publishes them.** `vX.Y.Z` starts
  [`publish-images.yml`](../../.github/workflows/publish-images.yml), which tags
  the images `X.Y.Z`, `X.Y` and `latest`. The last two only move forwards, so a
  fix for an older line never becomes `latest`. The workflow can be run by hand
  for a tag that has no images yet; it builds that tag's source.
- **For amd64 and arm64.** Each is built on a runner of its own type. Nothing is
  emulated, so the build is quick, and the images are started where they would
  run.
- **Started before they are published.** The build job starts the whole stack
  from the images it made, with building and downloading turned off, and waits
  until every service is healthy. A pull request that changes a Dockerfile runs
  the same job without publishing.
- **Two jobs, like the SDKs** (decision 0033). The build job can only read. The
  publish job can write packages and runs no project code: it pushes the files
  it was handed.
- **Signed.** Each image gets a GitHub build provenance attestation before
  `latest` moves:
  `gh attestation verify oci://ghcr.io/heek1/pulse-api:latest --repo Heek1/pulse`.
- **One Compose file for both ways.** Its services name the published image and
  the source to build it from. `docker compose up` downloads,
  `docker compose up --build` builds. `PULSE_VERSION` picks a release; without it
  the tag is `latest`.

## Consequences

- Trying Pulse needs Docker and a download, no compiler.
- An image built locally takes the published image's name on that machine. The
  plain `docker compose up -d` that follows a change in `.env` therefore keeps
  the version that is running, whichever way it was made. `docker compose pull`
  brings the released one back.
- `latest` can be older than the source beside it: a clone of `main` holds work
  that is not released yet. `--build` runs that work.
- The images are not scanned for vulnerabilities after they are published.
  Dependabot moves the base images every week, and the next release carries
  them.
- The architecture-specific tags (`X.Y.Z-amd64`, `X.Y.Z-arm64`) stay visible in
  the registry. They are what the common tag points to.

## Alternatives

- **Docker Hub.** The best-known place, but it needs an account, a token stored
  in the repository, and limits anonymous downloads.
- **A second Compose file for the images.** Then every command names two or
  three files, and a plain `docker compose up -d` in the same folder would
  quietly switch from the released images to building `main`.
- **Building arm64 under emulation** on one runner. Simpler to write; compiling
  .NET and Next.js under QEMU takes many times longer and fails in ways real
  hardware does not.
