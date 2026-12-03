# 0016. Give organisations two roles and hide what users cannot see

- **Status:** accepted
- **Date:** 2026-12-03

## Context

Signed-in users (decision 0015) need to create projects, issue and revoke ingest
keys, and share an organisation with teammates. Every one of those endpoints
takes ids from the URL, so a missing check is an insecure direct object
reference that exposes another tenant. The model already has organisations,
memberships with a role, projects and keys (decision 0008).

## Decision

- **Two roles.** Members read everything in the organisation: projects, key
  lists (prefixes only), members and, later, traces. Owners also change things:
  rename the organisation, add, re-role and remove members, create and update
  projects, create and revoke keys. Anyone can create an organisation and owns
  it. Every member can leave.
- **404, not 403, outside your organisations.** Access is resolved in one query
  per request from the signed-in user to the organisation (or project →
  organisation). If the user is not a member, the answer is `not_found`,
  exactly as for an id that does not exist, so ids reveal nothing. Members get
  `403 forbidden` only for owner actions inside their own organisation. A key
  or member id is always looked up inside the project or organisation from the
  URL, never on its own.
- **An organisation always has an owner.** Re-roling and removing members lock
  the organisation row (`SELECT … FOR UPDATE`) and refuse to remove or demote
  the last owner (`409 last_owner`). Two owners demoting each other at the same
  moment leave one owner.
- **Members are added by GitHub login**, case-insensitively, and only if that
  person has signed in to this Pulse once. A login that matches two Pulse users
  (one renamed on GitHub since their last sign-in) is refused rather than
  guessed. There are no invitations yet: the added user simply sees the
  organisation.
- **Keys are shown once.** Creating a key returns the full key in that single
  response; lists show the prefix, name and dates only. Revoking is idempotent
  and takes effect within the authenticator's 60-second cache (decision 0009).
- **Projects:** the slug is derived from the name unless given, unique within
  the organisation, and never changes (SDK configuration and links may use it).
  A retention change applies to traces that start arriving afterwards
  (decision 0008).
- **Limits** against abuse: 20 organisations per user, 100 members per
  organisation, 50 projects per organisation, 20 active keys per project,
  16 KiB request bodies. Names are 1–100 characters without control or
  invisible formatting characters (no bidirectional overrides).
- Changes to members and keys are logged with the acting user's id; the
  tamper-evident audit log comes in Milestone 5.

## Consequences

- One extra indexed lookup per request; no caching of roles, so a removed
  member loses access on their next request.
- A member can see key prefixes and member logins of their organisation, which
  is what a teammate needs. Only owners can create keys, so a member cannot
  write data into a project.
- No invitations or ownership transfer flow yet beyond promoting another member
  to owner; deleting organisations and projects waits for the data-export and
  deletion work in Milestone 6.
