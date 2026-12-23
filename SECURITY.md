# Security policy

Pulse stores traces of LLM applications, which can contain prompts, outputs and
identifiers. Security is a first-class requirement, not an afterthought. The
threat model — assets, trust boundaries, STRIDE per component, and the status
of every mitigation — lives in [`docs/THREAT-MODEL.md`](docs/THREAT-MODEL.md).

## Supported versions

Security fixes land on `main` and go out in the next
[release](https://github.com/Heek1/pulse/releases) of Pulse, and of the SDKs when
they are affected. Older releases do not get fixes of their own;
[upgrading](README.md#upgrading) takes a few commands.

| Version | Supported |
|---|---|
| The latest release and `main` | Yes |
| Older releases and commits | No |

## Reporting a vulnerability

**Please do not open a public issue for security problems.**

Report privately through GitHub:
[**Report a vulnerability**](https://github.com/Heek1/pulse/security/advisories/new).

Include, if you can:

- the affected component (SDK, ingest API, worker, dashboard, deployment files);
- steps to reproduce, or a proof of concept;
- the impact you expect (data exposure, cross-tenant access, denial of service, …).

You can expect an acknowledgement within **3 working days** and a first
assessment within **7 days**. Fixes are released as soon as they are ready; you
will be credited in the advisory unless you prefer otherwise.

## Scope

In scope: everything in this repository — the SDKs, the API and workers, the
dashboard, the Docker and CI configuration.

Out of scope: denial of service by sheer volume against a self-hosted instance
you do not own, social engineering, and issues in third-party dependencies that
are already public (please report those upstream; we track them via Dependabot).

## How Pulse is protected

A summary of the controls (details in the threat model):

- **API keys** are `pk_<prefix>_<secret>`; only the prefix and an Argon2id hash
  are stored, comparison is constant-time, keys are shown once and revocable.
- **Tenant isolation:** every query is scoped by a `project_id` that the server
  derives from the key or the signed-in user's membership, never from client
  input alone. An integration test suite actively attempts cross-tenant access.
- **Input limits:** strict schemas, unknown fields rejected, batch ≤ 1 MB and
  ≤ 500 spans, gzip-bomb protection, parameterised queries only.
- **Rate limits** per API key and per IP, answered with `429` and `Retry-After`.
- **Outbound requests** (webhooks, replay, judges) are HTTPS-only and blocked from
  private, loopback and link-local addresses after DNS resolution.
- **Privacy Shield:** the SDK masks emails, phone numbers, IBANs, card numbers,
  API keys and JWTs before data leaves the application.
- **Supply chain:** pinned dependencies and lockfiles, actions pinned by commit
  SHA, Dependabot, CodeQL, gitleaks and dependency review on every pull request,
  non-root container images.
