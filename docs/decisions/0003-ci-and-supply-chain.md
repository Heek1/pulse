# 0003. CI and supply-chain baseline

- **Status:** accepted
- **Date:** 2026-12-02

## Context

Pulse handles API keys and LLM traffic, so its own build pipeline is part of
the attack surface. The CI must also stay free (public repository, no paid
services) and must not depend on accounts the maintainer has not created.

## Decision

1. **Actions are pinned by full commit SHA**, with the release tag in a trailing
   comment. Dependabot updates the SHAs weekly in one grouped pull request.
2. **Least privilege:** every workflow starts with `permissions: {}` and each
   job requests only what it needs; checkouts use `persist-credentials: false`.
3. **Security tools run as release binaries verified by SHA-256**, not through
   third-party wrapper actions: gitleaks (the official action requires a licence
   key for organisations) and actionlint. Version and checksum live together in
   the workflow `env` block.
4. **Checks on every pull request:** CodeQL (`security-extended` queries),
   gitleaks over the full history, dependency review (fails on moderate+
   vulnerabilities and on non-permissive licences), actionlint for workflows.
5. **Languages and jobs are added with their code.** CodeQL starts with the
   `actions` language; `csharp`, `python` and `javascript-typescript` join the
   matrix in the pull requests that introduce that code, and so do the SDK and
   dashboard CI jobs. A job that runs against an empty directory proves nothing.
6. **Coverage badge without a third-party account:** CI on `main` writes a
   [shields.io endpoint](https://shields.io/badges/endpoint-badge) JSON file to
   an orphan `badges` branch; the README renders it through shields.io.

## Consequences

- Supply-chain attacks through moved tags are not possible for actions; tool
  downloads are tamper-evident.
- Tool version bumps for gitleaks and actionlint are manual (version + checksum),
  because Dependabot cannot see them. This is a deliberate, rare chore.
- No Codecov or similar service is required; the badge is computed from the
  same Cobertura report that CI already produces.
