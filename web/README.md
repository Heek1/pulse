# Pulse dashboard

The web dashboard: Next.js 16 (App Router), React 19, TypeScript. Design notes:
[decision 0018](../docs/decisions/0018-dashboard-foundation.md); the API it
reads: [dashboard API](../docs/api/dashboard.md).

## Develop

Run the API (for example the Compose stack from the repository root, with the
fake GitHub so you can sign in), then the dashboard's development server:

```bash
docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.fake-github.yml up -d --build
docker compose stop web          # free port 3000 for the development server
cd web
npm ci --ignore-scripts
npm run dev                      # http://localhost:3000
```

The server forwards `/auth/*` and `/v1/*` to `PULSE_API_URL`
(default `http://localhost:8080`). On Windows, if Turbopack fails on long
paths, use `npx next dev --webpack`.

| Script | What it does |
|---|---|
| `npm run dev` | Development server with fast refresh |
| `npm run typecheck` | Route types, then `tsc` in strict mode |
| `npm run lint` | ESLint; any warning fails |
| `npm test` | Unit tests (Vitest) |
| `npm run build` | Production build (standalone server in `.next/standalone`) |
| `npm run dev:demo` | The static demo with fast refresh, at http://localhost:3000/pulse |
| `npm run build:demo` | The static demo as plain files in `out/`, served from `/pulse` |

## The static demo

The demo at https://heek1.github.io/pulse/ is this dashboard, built as static
files that need no API. In the browser, `lib/demo/simulator.ts` generates the
traffic of a support assistant, and `lib/demo/demoApi.ts` answers the
dashboard's API from it. Nothing can be changed there. Files that belong to
only one build are named `*.app.tsx` (the real dashboard) or `*.demo.tsx` (the
demo). See [decision 0021](../docs/decisions/0021-static-demo.md). Every
change to `web/` on `main` publishes it ([`pages.yml`](../.github/workflows/pages.yml)).

The demo's front page (`app/page.demo.tsx`) says what Pulse is, next to live
pieces of the demo: the Heartbeat, a recent trace's waterfall and the Models
table, from `components/landing/`.

The same simulator sends its traffic to a real Pulse with `make demo`
([`examples/simulator`](../examples/simulator)).

Set `NEXT_PUBLIC_BASE_PATH` to serve the demo from another path (an empty value
serves it from the root).

## Layout

```
app/            routes: /sign-in, and the signed-in pages under (app)/
components/     brand (logo, dot-matrix ECG), shell, ui primitives, providers
lib/            API client and types, formats, model colours, security rules
lib/demo/       the simulator and the in-browser API of the static demo
components/landing/  the static demo's front page
proxy.app.ts    API forwarding, session gate, CSP nonce and security headers
e2e/            end-to-end tests and the fake GitHub they sign in with
```

Pages never call `fetch` directly: they use `PulseApi` (`lib/api/source.ts`)
through `useApi()`, so the static demo can provide bundled data instead.
