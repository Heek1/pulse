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

## Layout

```
app/            routes: /sign-in, and the signed-in pages under (app)/
components/     brand (logo, dot-matrix ECG), shell, ui primitives, providers
lib/            API client and types, formats, model colours, security rules
proxy.ts        API forwarding, session gate, CSP nonce and security headers
e2e/            end-to-end tests and the fake GitHub they sign in with
```

Pages never call `fetch` directly: they use `PulseApi` (`lib/api/source.ts`)
through `useApi()`, so the static demo can provide bundled data instead.
