# 0036. Load testing ingest with k6

- **Status:** accepted
- **Date:** 2026-12-07

## Context

The architecture makes two promises about load (docs/ARCHITECTURE.md): the API
acknowledges a batch without touching PostgreSQL, with p99 under 20 ms, and a
worker writes tens of thousands of rows per second with binary `COPY`
(decision 0011). v1.0 needs numbers for both, measured in a way anyone can
repeat on their own machine, and published with the hardware they came from.

Three things make a naive test misleading:

- **The rate limits measure themselves.** One key from one address sends
  everything, so the per-key and per-address token buckets (50 and 100
  requests per second by default) would refuse most of the traffic.
- **A 202 is only half the path.** The API can accept far more than the
  workers store; then the stream grows until backpressure answers 429. A test
  that stops at the HTTP answer would report a throughput nothing persists.
- **A shared machine.** A developer usually has a Pulse running already; the
  test must not stop it, reuse its database, or replace its images.

## Decision

- **k6, in a container** (`grafana/k6`, AGPL-3.0, run as a separate tool and
  not distributed with Pulse), pinned by digest in
  `deploy/docker-compose.load.yml` and started by `tests/load/run.sh` (or
  `make load`). The script, `tests/load/ingest.js`, uses only k6's built-in
  modules, so nothing is fetched at run time.
- **Open model at a fixed rate.** A `constant-arrival-rate` scenario sends
  `RATE` batches per second whether or not earlier ones have been answered, so
  a slow API shows up as latency and dropped iterations instead of quietly
  lowering the load. Ten seconds at a fifth of the rate warm the JIT first and
  are left out of the measured numbers.
- **Realistic batches.** Each batch is `SPANS` spans (50 by default, half the
  SDKs' flush size) in traces of five: a chain with retrieval, two model calls
  with prompts and outputs, and a tool. Models come from the seeded prices, so
  the worker prices every call.
- **An isolated stack.** The compose project is `pulse-load`, publishes no host
  ports, tags its images `pulse-*:load`, and is removed with its volumes at the
  end unless `KEEP=1`.
- **Rate limits lifted, backpressure kept.** The load stack raises the per-key
  and per-address limits to 100,000 requests per second; the backlog limit
  stays as shipped, so a worker that falls behind is visible as `backpressure`
  refusals.
- **End to end.** After k6 finishes, `run.sh` counts the load project's spans
  in PostgreSQL until it equals the number k6 saw accepted, and reports how long
  the workers needed to catch up. A run fails if a span is missing after ten
  minutes, or if k6's thresholds (p95 under 10 ms, p99 under 20 ms, fewer than
  0.1% failed requests) are crossed.
- **Results in the docs, with their hardware.** `docs/LOAD-TEST.md` records the
  machine, the settings and the numbers of each published run.

## Consequences

- The numbers describe one API and one worker on one machine with the shipped
  PostgreSQL settings; they are a floor for a single node, not a capacity plan.
- k6 and the stack share the machine's CPUs, so the client's own cost is part
  of what is measured; the report lists each container's CPU to show where the
  time went.
- The dashboard's read path is not covered: it needs a signed-in session and
  its cost depends on the data's shape more than on the request rate.
