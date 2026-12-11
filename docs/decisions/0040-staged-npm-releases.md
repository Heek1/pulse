# 0040. Staged releases on npm

- **Status:** accepted
- **Date:** 2026-12-09

## Context

Decision 0033 publishes the SDKs from `publish-sdks.yml` with trusted
publishing. The only human step is the required reviewer on the GitHub
environment.

npm made staged publishing generally available in 2026. `npm stage publish`
puts a version in a queue, and the version becomes installable only when a
maintainer approves it, on npmjs.com or with `npm stage approve`. Approval
always asks for the maintainer's second factor, and an OIDC token from a
workflow can stage but never approve. Trusted publishers created since
September 2026 allow only staging unless the maintainer also allows
`npm publish`, and npm recommends leaving it that way.

The trusted publisher for `pulse-llm`, added on 2026-12-09, is stage-only, so
the workflow's `npm publish` would be refused.

## Decision

- The npm publish job runs `npm stage publish` on the tarball the build job
  packed, with provenance as before. It checks that npm is 11.15.0 or later,
  the first version that can stage; Node 24 ships a newer one.
- The trusted publisher stays stage-only, and the package's publishing access
  requires 2FA and disallows tokens.
- A release reaches npm only after two approvals: the GitHub environment's
  reviewer lets the job run, and a maintainer approves the staged version with
  2FA on npm. (Since 2026-12-11 only the second; see the last consequence.)
- PyPI has no staging, so Python releases are unchanged.

## Consequences

- Whoever takes over the maintainer's GitHub account can at most stage a
  version; making it installable still needs the npm account's second factor.
- Each npm release has one more step ([docs/RELEASING.md](../RELEASING.md)). A
  staged version that is never approved is never installable, and
  `npm stage reject` removes it.
- Version 0.1.0 was published by hand, because a trusted publisher can only be
  added to a package that exists. Version 0.1.2 is the first release from the
  workflow; it also validates the trusted publisher, which npm expires if it is
  not used within two days. The run for 0.1.1 stopped before it reached npm,
  because npm read the tarball path without `./` as a GitHub repository.
- On 2026-12-11 the TypeScript SDK 0.2.0 run failed three times after
  approval: Rekor, which records the provenance signature, refused new entries
  during a sigstore incident. The job now retries that error up to six times a
  minute apart, so one approval survives a short outage. Each attempt signs
  afresh, so a retry cannot collide with an entry an earlier attempt left in
  the log.
  A re-run uses the workflow of the tagged commit, so 0.2.0 could not get the
  retry; it never reached npm, and the same code was released as 0.2.1.
- On 2026-12-11 the maintainer removed the required reviewer from the `npm`
  environment, which asked for the same person's approval twice per release.
  The approval with 2FA on npm is now the one human step. The environment
  still accepts only `typescript-sdk/v*` tags, so whoever can push such a tag
  can stage a version, but making it installable still needs the npm
  account's second factor. The `pypi` environment keeps its reviewer, because
  PyPI has no staging.
