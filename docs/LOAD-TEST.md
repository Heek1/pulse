# Load test

How much traffic one Pulse node takes, measured with [k6](https://k6.io) against
the ingest path: the SDKs' `POST /v1/spans`, the Redis stream, and the workers
writing to PostgreSQL. The method is in
[decision 0036](decisions/0036-load-test-with-k6.md); this page has the results
and how to repeat them.

## Summary

On one laptop, with the shipped settings and k6 sharing the machine:

- **The API answers in about a millisecond.** Median 1.1 ms and p99 2.6 ms at
  10,000 spans per second. p99 stays under the 20 ms target at every rate
  tried, including twice what the workers can store.
- **One worker stores about 30,000 spans per second.** Up to 20,000 spans per
  second it keeps up with no backlog at all; above about 30,000 the stream
  fills and ingest refuses the excess with `429 backpressure`, as designed.
- **A second worker raises that to about 40,000 spans per second**, where
  Redis (one core) and PostgreSQL become the limit.
- **Nothing accepted is lost.** In every run, PostgreSQL ended up holding
  exactly the spans the API had accepted, up to 2.47 million in one run.

## Results

Each run sends batches of 50 spans (about 19 KB of JSON) at a fixed rate for
60 seconds, after 10 seconds of warm-up at a fifth of the rate. A batch holds
ten traces of five spans each: a chain, retrieval, two model calls with their
prompt and answer, and a tool. Latency is measured by k6 from sending a
request to receiving the answer, over the 60 measured seconds only.

| Workers | Offered spans/s | Accepted spans/s | Refused batches | Median | p95 | p99 | Max | Caught up after |
|--:|--:|--:|--:|--:|--:|--:|--:|--:|
| 1 | 10,000 | 10,000 | 0% | 1.13 ms | 1.97 ms | 2.61 ms | 65 ms | 0 s |
| 1 | 20,000 | 20,000 | 0% | 1.13 ms | 1.94 ms | 3.11 ms | 59 ms | 0 s |
| 1 | 40,000 | 30,287 | 24.3% | 1.34 ms | 3.34 ms | 7.44 ms | 104 ms | 11 s |
| 1 | 60,000 | 27,171 | 54.7% | 1.66 ms | 4.41 ms | 10.02 ms | 103 ms | 12 s |
| 2 | 40,000 | 39,488 | 1.3% | 1.63 ms | 4.34 ms | 9.92 ms | 101 ms | 15 s |
| 2 | 60,000 | 39,198 | 34.6% | 2.04 ms | 7.14 ms | 15.25 ms | 94 ms | 6 s |

- **Accepted spans/s** is what the API took during the measured minute. Past
  the workers' pace the stream reaches its limit of 10,000 batches, and from
  then on the API accepts only as fast as the workers drain it.
- **Refused batches** were all `429 backpressure` with `Retry-After: 5`. The
  SDKs keep such a batch and send it again; k6 does not, so it counts them.
- **Caught up after** is how long after the last request PostgreSQL held every
  accepted span: the backlog, up to 500,000 spans, written once the API
  stopped competing for the CPU.
- The rows with refusals fail k6's thresholds (fewer than 0.1% failed
  requests) on purpose: they show what overload looks like.

Peak CPU per container, in cores, from `docker stats` every five seconds:

| Workers | Offered spans/s | API | Worker(s) | PostgreSQL | Redis |
|--:|--:|--:|--:|--:|--:|
| 1 | 10,000 | 0.64 | 0.44 | 0.69 | 0.13 |
| 1 | 20,000 | 0.72 | 0.41 | 0.79 | 0.36 |
| 1 | 40,000 | 1.41 | 0.52 | 0.85 | 0.72 |
| 1 | 60,000 | 1.94 | 0.41 | 0.85 | 0.93 |
| 2 | 40,000 | 1.51 | 0.41 + 0.40 | 1.67 | 1.04 |
| 2 | 60,000 | 2.05 | 0.46 + 0.45 | 1.68 | 1.01 |

A worker uses under half a core: it reads up to 50 batches, writes them in
one transaction with binary `COPY`, and only then reads again
([decision 0011](decisions/0011-stream-consumer.md)), so its pace is set by
round trips to Redis and PostgreSQL rather than by its own CPU. More workers
on the same stream add up until Redis, which runs on one core, is busy.

## The machine

| | |
|---|---|
| CPU | Intel Core i7-13620H (10 cores, 16 threads), a laptop |
| Memory | 32 GB; Docker Desktop on WSL 2 with 16 CPUs and 15.5 GiB |
| Docker | Engine 29.9.3 |
| Pulse | built from `main` at 94401a6 on 7 December 2026; shipped settings except the ingest rate limits |
| PostgreSQL, Redis | 17.12 and 7.4.12, as in `deploy/docker-compose.yml`, untuned |
| k6 | 2.4.0, in a container on the same machine |

k6, the API, the workers, Redis and PostgreSQL all share these CPUs, so the
numbers are a floor for a single node. On a server where PostgreSQL has its
own disks and cores, expect more.

## Run it yourself

You need Docker with Compose and a POSIX shell (Git Bash works on Windows).

```sh
make load                          # or: sh tests/load/run.sh
RATE=400 DURATION=2m make load     # 400 batches per second for two minutes
WORKERS=2 RATE=800 make load       # two workers on the stream
SPANS=100 make load                # the SDKs' full batch size
KEEP=1 make load                   # leave the stack running afterwards
```

`run.sh` builds the images and starts PostgreSQL, Redis, the API and the
workers as a compose project of their own, `pulse-load`, with no ports on the
host, so a Pulse you already run is not touched. It creates an ingest key,
runs `tests/load/ingest.js` in k6's container, then waits until PostgreSQL
holds every span k6 saw accepted. At the end it removes the stack and its
volumes, and prints each container's busiest moment. The full k6 summary is
in `tests/load/results/summary.json`.

The run exits with an error when a span is missing after ten minutes, or when
k6's thresholds are crossed: p95 under 10 ms, p99 under 20 ms, fewer than
0.1% failed requests. The load stack lifts the per-key and per-address rate
limits (`Pulse:Ingest`), because one key from one address sends everything;
the backlog limit stays as shipped.

## What this does not cover

- **The dashboard.** Its queries read rollups and one trace at a time; their
  cost depends on how much data a project keeps more than on the request rate.
- **OTLP ingest.** `POST /v1/traces` shares the stream and the workers, so the
  storage side is the same; decoding protobuf costs the API a little more.
- **Several API instances.** The API keeps no state between requests, so more
  instances behind a load balancer add up until Redis is the limit.
