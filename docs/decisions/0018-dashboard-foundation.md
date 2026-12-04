# 0018. Dashboard foundation: one origin, nonce CSP, a swappable data layer

- **Status:** accepted
- **Date:** 2026-12-04

## Context

The dashboard is a Next.js application in `web/` that talks to the dashboard
API (decisions 0015–0017). It must keep the session cookie first-party, carry
a strict Content-Security-Policy, run as a small hardened container next to the
API, and later be built as a static demo with bundled data (Milestone 4)
without rewriting its pages. It must also look like Vlad's portfolio
(heek1.github.io), which sets the palette, the type and the dot-matrix motif.

## Decision

- **Next.js 16 App Router** with React 19 and TypeScript in strict mode
  (`noUncheckedIndexedAccess`). No UI kit and no data-fetching library: the
  components are small and ours, and the dependency list stays at three runtime
  packages. Tests use Vitest for logic (formats, the API client, security
  rules); browser flows are covered by Playwright end to end.
- **One origin, forwarded at run time.** `proxy.ts` forwards `/auth/*` and
  `/v1/*` to `PULSE_API_URL`, read on every request rather than frozen into the
  build, so one image works with any API address. Only the configured origin is
  used and request paths are assigned to it, never resolved against it, so no
  request can make the dashboard's server call another host.
- **Session gate.** Pages other than `/sign-in` redirect to sign-in when no
  session cookie is present; this saves a round trip and never replaces the
  API's own check of every request. An expired session found by the API sends
  the browser to sign in again, back to the same page afterwards.
- **Nonce CSP on every page.** `proxy.ts` makes a fresh 128-bit nonce per
  request; scripts need it (`'strict-dynamic'`), styles need it in production,
  and everything else is `'self'`, except GitHub avatars. Frames, plugins,
  `<base>` and form targets elsewhere are forbidden. Pages are therefore
  rendered per request (`connection()` in the root layout). `style-src-attr
  'unsafe-inline'` remains, because chart and waterfall positions are style
  attributes; attribute styles cannot run script. The pages also send
  `nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`,
  `Cross-Origin-Opener-Policy: same-origin`, a closed `Permissions-Policy`, and
  HSTS over https.
- **A data layer the demo can replace.** Pages never call `fetch`; they use
  `PulseApi` (`web/lib/api/source.ts`) from a React context. The running
  dashboard provides the HTTP implementation, which adds the CSRF token to
  every change, fetches a new one once if the session changed, and turns
  problem documents into errors that name the field. The demo build will
  provide an implementation over bundled data. Data is loaded in the browser,
  so pages behave the same with either.
- **Design system in CSS.** Tokens in `app/globals.css` (near-black ground,
  layered surfaces, green `#30D158` for healthy and live, red errors, amber
  warnings, a mint focus ring), CSS modules per component, fonts served by the
  dashboard itself through `next/font` (Bricolage Grotesque, Figtree,
  JetBrains Mono). Model colours come from a stable hash into a palette kept
  apart from the status colours, so a model has one colour everywhere. The
  dot-matrix ECG (`lib/ecg.ts`) draws the logo, the sign-in page and the "no
  signal" empty states, and will drive the Heartbeat.
- **Container.** A multi-stage build: `npm ci --ignore-scripts` from the lock
  file, `next build` with standalone output, then a distroless Node.js image as
  a non-root user with a read-only root filesystem; base images are pinned by
  digest. Compose runs it as `web` on port 3000.
- **No image optimisation.** Next.js installs `sharp` for resizing images, and
  sharp ships libvips binaries under LGPL-3.0, outside the licence policy. The
  dashboard has no photos to resize (its marks are SVG and canvas), so
  `images.unoptimized` is on and an npm override points `sharp` at a small
  local stand-in (`web/stubs/sharp`) that throws if anything ever loads it.
  `caniuse-lite` (CC-BY-4.0) stays: it is browser-support data read by the
  build tools, not code, and it is not part of the built server; the
  dependency review allows it by name.
- **Trying it without GitHub.** `deploy/docker-compose.fake-github.yml` adds a
  dependency-free fake GitHub (`web/e2e/fake-github`) for the end-to-end tests
  and for local trials, using the configurable endpoints of decision 0015. It
  is never part of the default stack.

## Consequences

- No page can be served from a CDN as static HTML while it carries a nonce;
  for an authenticated dashboard this costs little.
- The dashboard's server sees every API request and response; it adds no
  logging of bodies, and the API remains the only place that checks sessions.
- The static demo needs its own build configuration (no proxy, no per-request
  rendering) and a `PulseApi` over bundled data; pages stay unchanged.
- Adding a raster image later means serving it at its final size, or revisiting
  the image decision with a permissively licensed optimiser.
- CI gains a dashboard job (type-check, lint without warnings, unit tests,
  production build), CodeQL for JavaScript and TypeScript, and Dependabot for
  npm and the dashboard's base images.
