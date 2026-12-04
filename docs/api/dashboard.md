# Dashboard API

The dashboard's own API: sign-in, the signed-in user, organisations, members,
projects and keys (and, as Milestone 3 lands, traces). Browsers reach it through the dashboard's
origin; it is authenticated by a session cookie, never by an API key. Design
notes: [decision 0015](../decisions/0015-dashboard-sign-in-and-sessions.md).

## Sign-in

| Route | What it does |
|---|---|
| `GET /auth/providers` | `{"github": true}` when GitHub sign-in is configured |
| `GET /auth/github?returnUrl=/traces` | Redirects to GitHub (authorization code + PKCE, no scopes) |
| `GET /auth/github/callback` | GitHub returns here; on success the session cookie is set and the browser goes to `returnUrl` |
| `GET /auth/csrf` | `{"token": "…"}` for the `X-CSRF-Token` header |
| `POST /auth/sign-out` | Ends the session (`204`) |
| `GET /v1/me` | The signed-in user, their organisations (with role) and projects |

`returnUrl` must be a path on the dashboard (`/traces?model=gpt-4.1`); anything
else — absolute or protocol-relative URLs, backslashes, control characters —
is replaced by `/`. A failed sign-in redirects to `/sign-in?error=<code>`:

| `error` | Meaning |
|---|---|
| `access_denied` | The user cancelled on GitHub |
| `not_allowed` | The login is not in `Pulse:Auth:AllowedLogins` |
| `github_unavailable` | GitHub did not answer the profile request |
| `github_profile_invalid` | GitHub's profile could not be used |
| `sign_in_failed` | Anything else, such as an expired or forged `state` |

The first sign-in creates a personal organisation named after the GitHub login,
with the user as owner and one project, `default`.

```json
GET /v1/me
{
  "user": { "id": "0193…", "login": "octocat", "name": "The Octocat", "avatarUrl": "https://avatars.githubusercontent.com/u/583231" },
  "organizations": [{
    "id": "0193…", "name": "octocat", "role": "owner",
    "projects": [{ "id": "0193…", "name": "Default", "slug": "default", "retentionDays": 30 }]
  }]
}
```

## Organisations, projects and keys

Members of an organisation read; owners change things ([decision 0016](../decisions/0016-organisations-roles-and-management-api.md)).
Anything outside the user's organisations answers `404 not_found`, exactly
like an id that does not exist.

| Route | Who | What it does |
|---|---|---|
| `POST /v1/organizations` `{"name"}` | anyone signed in | Creates an organisation; the creator owns it (`201`) |
| `PATCH /v1/organizations/{id}` `{"name"}` | owner | Renames it |
| `GET /v1/organizations/{id}/members` | member | Members, owners first |
| `POST /v1/organizations/{id}/members` `{"login", "role"?}` | owner | Adds someone who has signed in to Pulse once; `role` is `member` (default) or `owner` |
| `PATCH /v1/organizations/{id}/members/{userId}` `{"role"}` | owner | Changes a role |
| `DELETE /v1/organizations/{id}/members/{userId}` | owner, or the member themself | Removes a member, or leaves (`204`) |
| `GET /v1/organizations/{id}/projects` | member | Projects |
| `POST /v1/organizations/{id}/projects` `{"name", "slug"?, "retentionDays"?}` | owner | Creates a project (`201`); the slug comes from the name unless given |
| `GET /v1/projects/{id}` | member | One project |
| `PATCH /v1/projects/{id}` `{"name"?, "retentionDays"?}` | owner | Renames it or changes retention (new traces only); the slug never changes |
| `GET /v1/projects/{id}/keys` | member | The 100 newest keys: id, name, prefix, `createdAt`, `lastUsedAt`, `revokedAt` |
| `POST /v1/projects/{id}/keys` `{"name"}` | owner | Creates a key (`201`); the response holds the full `key` — **the only time it is shown** |
| `DELETE /v1/projects/{id}/keys/{keyId}` | owner | Revokes it (`204`, idempotent); ingest refuses it within 60 seconds |

```json
POST /v1/projects/0193…/keys   {"name": "production"}
201 {"id": "0193…", "name": "production", "prefix": "q7hm2xb4ka", "key": "pk_q7hm2xb4ka_…"}
```

Rules: names are 1–100 characters without control characters; slugs are 1–64
lowercase letters, digits or dashes; `retentionDays` is 1, 7, 30 or 90. Limits:
20 organisations per user, 100 members per organisation, 50 projects per
organisation, 20 active keys per project, request bodies up to 16 KiB (`413`
above that). An organisation always keeps at least one owner.

## Sessions and cookies

- `__Host-pulse-session`: `Secure`, `HttpOnly`, `SameSite=Lax`, `Path=/`. It
  holds a random token; the server stores only its SHA-256 hash.
- A session ends 7 days after it was last used or 30 days after sign-in,
  whichever comes first, and immediately on sign-out.
- Every sign-in issues a new token and deletes the one the browser sent.
- On a local `http://localhost` dashboard the session cookie is named
  `pulse-session` (Chrome refuses `__Host-` cookies over http) and is still
  `Secure`. Chrome, Edge and Firefox accept that on `localhost`; Safari does
  not, so use one of them or serve the dashboard over https.

## CSRF

Every `POST`, `PUT`, `PATCH` and `DELETE` must:

1. carry `X-CSRF-Token` with the token from `GET /auth/csrf`. It is derived
   from the session, so it works only with that session and changes at every
   sign-in; fetch it again after signing in. `GET /auth/csrf` itself needs a
   session (`401` otherwise), and
2. come from the dashboard itself: requests whose `Sec-Fetch-Site` is
   `same-site` or `cross-site` are refused, even with a valid token.

## Configuration

| Setting | Environment | Notes |
|---|---|---|
| `Pulse:Auth:PublicUrl` | `Pulse__Auth__PublicUrl` | The dashboard's origin, e.g. `https://pulse.example.com`. `http` only for `localhost`. |
| `Pulse:Auth:GitHub:ClientId` | `Pulse__Auth__GitHub__ClientId` | From a GitHub OAuth App. Without it, GitHub sign-in is off. |
| `Pulse:Auth:GitHub:ClientSecret` | `Pulse__Auth__GitHub__ClientSecret` | Never commit it. |
| `Pulse:Auth:GitHub:AuthorizationEndpoint`, `TokenEndpoint`, `UserInformationEndpoint` | `Pulse__Auth__GitHub__…` | Defaults to github.com; set for GitHub Enterprise Server |
| `Pulse:Auth:AllowedLogins` | `Pulse__Auth__AllowedLogins__0`, `__1`, … | Optional allow-list of GitHub logins |

Register the OAuth App at GitHub → Settings → Developer settings → OAuth Apps
with the callback URL `{PublicUrl}/auth/github/callback`. The API refuses to
start with settings that would be unsafe (an `http` public address that is not
`localhost`, a path in the public address, a client id without a secret,
`http` GitHub endpoints).

## Errors

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem documents
with a stable `code`.

### not_signed_in

`401`: no session, or it expired or was signed out. Sign in again.

### forbidden

`403`: the user's role in the organisation does not allow the action.

### csrf_rejected

`403`: a state-changing request without a valid `X-CSRF-Token`, or sent from
another site.

### not_found

`404`: the organisation, project, key or member does not exist, or the user is
not a member of the organisation it belongs to.

### validation_failed

`400`: a field is missing or invalid. `errors` names the field:
`{"errors": {"slug": ["…"]}}`.

### slug_taken

`409`: another project in the organisation already uses this slug. Choose
another `slug`.

### user_not_found

`404`: no one with this GitHub login has signed in to this Pulse instance (or
the login now matches two accounts because one was renamed). Ask them to sign
in once, then add them again.

### already_member

`409`: the user is already a member of the organisation.

### last_owner

`409`: the change would leave the organisation without an owner. Make someone
else an owner first.

### limit_reached

`409`: one of the limits above is reached; for keys, revoke one first.

### github_sign_in_disabled

`404`: `GET /auth/github` on an instance without a GitHub OAuth App.

## Response headers

Every API response carries `Cache-Control: no-store`,
`X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`,
`Content-Security-Policy: default-src 'none'; frame-ancestors 'none'` and
`Referrer-Policy: no-referrer`; `Strict-Transport-Security` when the public
address is `https`.
