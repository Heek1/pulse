<div align="center">

# Pulse

**Observability for LLM applications that acts, predicts and protects.**

[![CI](https://github.com/Heek1/pulse/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Heek1/pulse/actions/workflows/ci.yml)
[![CodeQL](https://github.com/Heek1/pulse/actions/workflows/codeql.yml/badge.svg?branch=main)](https://github.com/Heek1/pulse/actions/workflows/codeql.yml)
[![Coverage](https://img.shields.io/endpoint?url=https%3A%2F%2Fraw.githubusercontent.com%2FHeek1%2Fpulse%2Fbadges%2Fcoverage-dotnet.json)](https://github.com/Heek1/pulse/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-30D158.svg)](LICENSE)

</div>

Pulse shows what the language models inside your product are doing: every model
call and agent step, what it cost, how long it took, where it failed, and how
quality and spend change over time. Apps send data with a two-line SDK; Pulse
ingests it reliably and presents it in a fast, keyboard-first dashboard.

Most LLM observability tools only *show* data. Pulse also **acts on it**,
**predicts** where it is heading and **protects** what flows through it.

> **Status: early development.** Pulse is being built in public, milestone by
> milestone; see the [pull requests](https://github.com/Heek1/pulse/pulls?q=is%3Apr) for what landed.

## Signature features

| | Feature | What it does |
|---|---|---|
| 💓 | **Heartbeat** | An ECG of dots driven by real traffic: each beat is five seconds of requests, taller when busier, amber when slower than usual, red when one failed, flat when nothing arrives. Click a beat to open its trace. |
| 🔁 | **Model Swap Simulator & Replay** | "What would the last 30 days have cost on model X?" — re-prices recorded token counts offline. With your own provider key, replays any recorded call on another model and diffs the result. |
| 🛡️ | **Budget Guard** | Forecasts end-of-month spend and lets the SDK *warn*, *downgrade* to a cheaper model, or *block* when a budget is exceeded — recorded on every trace. |
| ⌘ | **Ask Pulse** | Ask "slowest Gemini calls from yesterday that failed" — translated into a typed, validated filter DSL, never into SQL. Trace content is never sent to a model. |
| 🔒 | **Privacy Shield & audit chain** | The SDK masks emails, phones, IBANs, card numbers, API keys and JWTs before data leaves your app. Admin actions go to a hash-chained, tamper-evident audit log. |

## Architecture

```mermaid
flowchart LR
    SDK["SDK<br/>Python · TypeScript"] -- "batched spans" --> API["Ingest API<br/>ASP.NET Core 10"]
    API -- "XADD" --> RS[("Redis Stream")]
    RS -- "consumer group" --> W["Workers<br/>.NET"]
    W -- "binary COPY" --> PG[("PostgreSQL 17<br/>daily partitions")]
    W -- "live events" --> PS[("Redis Pub/Sub")]
    PS --> HUB["Query API + SignalR"]
    PG --> HUB
    HUB --> WEB["Dashboard<br/>Next.js"]
```

The ingest API never touches the database on the hot path: it authenticates,
validates and enqueues, then answers `202`. Workers price spans, bulk-write them
with idempotent `COPY`, maintain per-minute rollups and publish live events.
Read the full design in [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) and the
reasoning behind it in [`docs/decisions/`](docs/decisions/).

## Quick start

```bash
git clone https://github.com/Heek1/pulse.git && cd pulse
docker compose up -d --build
export PULSE_API_KEY=$(docker compose exec -T worker /app/pulse create-key --project demo)
curl http://localhost:8080/v1/spans \
  -H "Authorization: Bearer $PULSE_API_KEY" \
  -H "Content-Type: application/json" \
  -d '{"spans":[{"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","spanId":"00f067aa0ba902b7",
       "kind":"llm","name":"chat","startedAt":"2026-12-02T12:00:00Z","endedAt":"2026-12-02T12:00:01Z",
       "status":"ok","provider":"openai","model":"gpt-4.1","inputTokens":1000,"outputTokens":500}]}'
```

The worker stores the span — with its cost — within a second. Use a current
timestamp: spans older than seven days are rejected.

From Python, the [SDK](sdk/python) does this for you (`pip install ./sdk/python`
until it is published). Any other client can use the
[ingest API](docs/api/ingest.md) directly.

The dashboard runs at <http://localhost:3000>. Signing in needs a GitHub OAuth
App (see [`.env.example`](.env.example)); to try it without one, start the stack
with a fake GitHub that only your machine can reach:

```bash
docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.fake-github.yml up -d --build
```

**Traces** lists requests as they arrive, filtered by time, status, model, name,
user, session or tag; a trace opens as a waterfall of its spans, with each
step's input, output, tokens and cost. The dashboard is keyboard-first: `⌘K`
(`Ctrl K`) jumps to any page, project or pasted trace id, `/` searches, `J` and
`K` move through traces or spans, `Enter` opens, `←` and `→` fold a step, and
`Esc` goes back. Above the list, the **Heartbeat** draws the
same traffic as it happens, with requests a minute, failures and the median
beside it. **Models** shows what each model costs, how fast it answers (median
and p95) and how often it fails, over the same ranges.

## Repository layout

```
src/        .NET services: Pulse.Api, Pulse.Worker, Pulse.Core, Pulse.Data
tests/      unit tests and Testcontainers integration tests
sdk/        Python and TypeScript SDKs
web/        Next.js dashboard
deploy/     Docker Compose and deployment files
examples/   sample apps and the synthetic traffic simulator
docs/       architecture, threat model, decision records
```

## Security

Security is designed in, not bolted on: hashed API keys, strict tenant
isolation tested by an adversarial integration suite, input limits, rate
limiting, SSRF-safe outbound calls, client-side PII masking and a pinned,
scanned supply chain. The [threat model](docs/THREAT-MODEL.md) maps every
threat to its mitigation and status; see [`SECURITY.md`](SECURITY.md) to report
a vulnerability.

## Contributing

See [`CONTRIBUTING.md`](CONTRIBUTING.md).

## Licence

[MIT](LICENSE) © 2026 Vladyslav Yuzevych
