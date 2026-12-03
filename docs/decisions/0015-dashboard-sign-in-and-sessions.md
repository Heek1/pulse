# 0015. Dashboard sign-in and sessions

- **Status:** accepted
- **Date:** 2026-12-03

## Context

The dashboard needs sign-in with GitHub, `Secure`/`HttpOnly`/`SameSite=Lax`
cookies, CSRF protection on every state-changing endpoint, and a new session at
every sign-in. Signed-in users read whole tenants, so a stolen or fixed session
is the most valuable thing an attacker can get from the browser side.

Two practical constraints: the dashboard (Next.js) and the API are separate
processes, and CI, the end-to-end tests and anyone trying Pulse locally cannot
use a real GitHub OAuth app (registering one needs an account and a secret).

## Decision

- **One origin.** The browser talks only to the dashboard; the dashboard's
  server forwards `/auth/*` and `/v1/*` to the API. Cookies are first-party and
  no CORS is needed. The API learns its public address from
  `Pulse:Auth:PublicUrl`, never from `Host` or `X-Forwarded-*` headers, so the
  OAuth redirect URI cannot be spoofed.
- **GitHub OAuth** through ASP.NET Core's OAuth handler: authorization code with
  PKCE and a `state` bound to a correlation cookie. Pulse asks for **no scopes**:
  the public profile (id, login, name, avatar, public e-mail) is all it needs,
  and the GitHub access token is dropped after one profile request. A user is
  identified by the numeric GitHub id, because logins can be renamed. Self-hosted
  instances can restrict sign-in with `Pulse:Auth:AllowedLogins`.
- **Configurable endpoints.** The authorize, token and profile URLs are settings
  (GitHub Enterprise Server works). Tests and the local stack point them at a
  fake GitHub, so the real sign-in code runs in CI and there is no
  "development login" in the product. Plain `http` is accepted only when the
  dashboard itself runs on a loopback address.
- **Server-side sessions, not signed cookies.** The session cookie holds a random
  256-bit token; PostgreSQL stores only its SHA-256 hash with the user, creation
  time and expiry. Sign-out deletes the row, so a copied cookie stops working at
  once. Sessions expire after 7 days without use and 30 days after sign-in,
  whichever comes first (the expiry is moved at most once an hour).
- **Rotation.** Every sign-in creates a new token and deletes the session the
  browser presented, if any. A session planted before sign-in (fixation) never
  becomes an authenticated one.
- **Cookies.** `__Host-pulse-session`: `Secure`, `HttpOnly`, `SameSite=Lax`,
  `Path=/`, no `Domain`. Every cookie is `Secure`, even on a local `http`
  dashboard: Chrome, Edge and Firefox treat `http://localhost` as a secure
  context for cookies. Only there the names drop the `__Host-` prefix, which
  Chrome refuses on `http`. Safari refuses `Secure` cookies on
  `http://localhost`, so a local dashboard needs another browser or https.
- **CSRF**, three independent layers on every `POST`/`PUT`/`PATCH`/`DELETE`
  that a cookie authenticates: `SameSite=Lax`; a token in the `X-CSRF-Token`
  header (from `GET /auth/csrf`) that is an HMAC of the secret session token, so
  it belongs to one session, changes at every sign-in and needs no cookie of its
  own (ASP.NET Core's antiforgery cookie cannot be `Secure` when the API is
  reached over the dashboard's internal http hop); and Fetch Metadata — a request whose `Sec-Fetch-Site` is anything other than
  `same-origin` or `none` is refused. Ingest uses bearer keys, not cookies, and
  is not affected.
- **Data-protection keys** (they protect the OAuth state and correlation
  cookie) are stored in PostgreSQL so every API instance shares them and a
  restart does not break sign-ins in progress.
- **First sign-in** creates the user, a personal organisation named after the
  login with the user as owner, and a project called `default`, so the next
  screen can already show how to send the first trace.
- **Every API response** carries `Cache-Control: no-store`, `nosniff`,
  `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY` and a
  `default-src 'none'; frame-ancestors 'none'` policy (the API never serves
  HTML); HSTS when the public address is `https`. The dashboard sets its own
  nonce-based policy for pages.

## Consequences

- Running Pulse with real GitHub sign-in needs a GitHub OAuth App with the
  callback `{PublicUrl}/auth/github/callback`; its id and secret are environment
  variables. The repository never contains them.
- Each dashboard request costs one primary-key lookup for the session; sessions
  can be listed and revoked per user later without changing the design.
- Data-protection keys are stored unencrypted in the database. Anyone who can
  read that table can already read every tenant's data, so this adds no new
  exposure; operators can add an XML encryptor later.
- The API trusts only its configured public address. A deployment behind a
  different host name must update `Pulse:Auth:PublicUrl`.
