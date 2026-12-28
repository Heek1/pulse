<div align="center">

# Pulse

**Open-source observability for LLM applications.**

[![CI](https://github.com/Heek1/pulse/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Heek1/pulse/actions/workflows/ci.yml)
[![CodeQL](https://github.com/Heek1/pulse/actions/workflows/codeql.yml/badge.svg?branch=main)](https://github.com/Heek1/pulse/actions/workflows/codeql.yml)
[![Coverage](https://img.shields.io/endpoint?url=https%3A%2F%2Fraw.githubusercontent.com%2FHeek1%2Fpulse%2Fbadges%2Fcoverage-dotnet.json)](https://github.com/Heek1/pulse/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-30D158.svg)](LICENSE)

**[Open the live demo](https://heek1.github.io/pulse/)** · [Quick start](#quick-start) · [How it works](#how-it-works) · [Security](#security) · [Docs](https://heek1.github.io/pulse/docs/)

<a href="https://heek1.github.io/pulse/projects/demo/traces/"><img src="docs/media/live.gif" width="880" alt="The Pulse Traces page. The Heartbeat, a line of green dots, beats every five seconds with the requests that arrived, and new requests appear at the top of the list."></a>

</div>

Pulse shows what the language models inside your product are doing: every model
call and agent step, what it was asked and what it answered, what it cost, how
long it took and where it failed. Your app sends it spans with a two-line
Python or TypeScript SDK that masks personal data before anything leaves the
process. Pulse
stores them reliably and shows them in a fast, keyboard-first dashboard.

The [live demo](https://heek1.github.io/pulse/) is the real dashboard, running
in your browser on a simulated support assistant: six models from three
providers, retries, failing tools, provider incidents and masked personal data.
There is nothing to sign up for.

## Signature features

| Feature | What it does | Status |
|---|---|---|
| **Heartbeat** | An ECG of dots driven by real traffic. Each beat is five seconds of requests: taller when busier, amber when slower than usual, red when one failed, flat when nothing arrives. Click a beat to open its request. New requests are pushed to the open page over SignalR about a second after they are stored. | In the dashboard |
| **Privacy Shield** | The SDK replaces emails, phone numbers, card numbers, IBANs, API keys and JWTs with placeholders before data leaves your app; the same value always gets the same placeholder. The dashboard shows how many values of each kind were masked, hour by hour and by span name, and warns when your own redact hook failed. Pulse only ever receives the counts. [Try it in the demo](https://heek1.github.io/pulse/projects/demo/privacy/). | In the SDK and the dashboard |
| **Model Swap Simulator** | What would the last 30 days have cost on another model? Pulse re-prices the recorded calls per day, feature and user, and estimates latency from that model's own calls. [Try it in the demo](https://heek1.github.io/pulse/projects/demo/models/swap/). To try one call for real, use Replay. | In the dashboard |
| **Replay** | Run a recorded model call again on another model, or with an edited prompt, and see both answers side by side: the words that differ are marked, with the tokens, cost and latency of each. Replay uses the project's own OpenAI or Anthropic key, which Pulse stores encrypted and never sends back to the browser. Only owners run replays; each one is rate-limited and written to the audit log. [Try it in the demo](https://heek1.github.io/pulse/projects/demo/traces/): open a request, choose a model call and press Replay (the demo calls no model and simulates the answer). | In the dashboard |
| **Audit log** | Every change to members, projects and keys, and every replay, goes into the organisation's hash chain: each entry holds the SHA-256 of the one before, and the database refuses to edit or delete entries. One button recomputes the whole chain and shows "Audit chain intact" or the first broken link; your browser also remembers the newest hash, to catch a rewrite of history later. [Try it in the demo](https://heek1.github.io/pulse/organizations/demo/#audit). | In the dashboard |
| **Budget Guard** | Daily and monthly budgets, with a cone of where spend is likely to end. Once a budget is used up the SDK does what the dashboard says: warns, switches to the cheaper model paired with the one asked for, or stops the call with `BudgetExceeded`. Each call it changed is marked on its trace. The SDK never waits for Pulse, and runs calls as asked when Pulse is down. [Try it in the demo](https://heek1.github.io/pulse/projects/demo/budget/). | In the SDK and the dashboard |
| **Alerts** | Rules on a project's error rate, p95 latency, cost or calls over a window of a minute to a day. When a rule starts or stops holding, the workers call your webhook with a JSON body signed with the rule's own secret, and keep trying for two hours if your endpoint is down. Webhooks go only to public HTTPS addresses, checked after the name is resolved. [Try it in the demo](https://heek1.github.io/pulse/projects/demo/alerts/). | In the dashboard |
| **Evals** | Rules that read the reply of each model call as Pulse stores it: it contains or avoids a text, matches a pattern, comes back as JSON or stays under a length. Judges grade a sample of calls against a criterion in plain words, with a model you pick and the project's own key, within a daily limit. Each call passes or fails with a reason, shown on its trace, and the Evals page shows pass rates by day and by model with the latest failures, and what each judge spent. Try a rule on the 20 most recent matching calls before saving it, then check the last 7 days with it. Patterns run in linear time, so no reply can stall the write path. Mark model calls with their prompt and version, and the Prompts page compares each evaluator's pass rate across versions. [Try it in the demo](https://heek1.github.io/pulse/projects/demo/evals/). | In the SDK and the dashboard |
| **User feedback** | Put a thumbs up and a thumbs down under your answers and send the click with one call of the SDK, with a comment if the person wrote one. Pulse shows it on the request and in its session, compares prompt versions by how helpful people found them, and charts the share of helpful answers day by day beside the latest comments. Two versions are compared only once each has 20 ratings, and called different only when chance would hardly explain the gap. Personal data in a comment is masked before it leaves your app. [Try it in the demo](https://heek1.github.io/pulse/projects/demo/traces/?feedback=comment&range=7d). | In the SDK and the dashboard |
| **Ask Pulse** | Ask about traces in plain words, from its page or the ⌘K command bar: "slowest Gemini calls from yesterday that failed", "how much did claude-sonnet-5-5 cost this week". The question becomes filters you can see and change before it runs, never SQL. Rules in your browser read it with no model key. With an Anthropic key set, Claude reads it on the server; it sees the question, never trace content, and its answer passes an allow-list before it runs. [Try it in the demo](https://heek1.github.io/pulse/projects/demo/ask/?q=slowest+Gemini+calls+from+yesterday+that+failed&window=yesterday&status=error&provider=google&sort=slowest). | In the dashboard |

### Privacy Shield

<a href="https://heek1.github.io/pulse/projects/demo/privacy/"><img src="docs/media/privacy.gif" width="880" alt="The Privacy Shield page: how many values the SDK masked in the last 7 days, and a matrix of dots with a row for each kind (email addresses, phone numbers, IBANs, API keys, card numbers, and an amber row for strings dropped because the redact hook failed). Moving along the rows shows each dot's count, and switching to 30 days redraws the matrix with one dot per day."></a>

What your app sends to the model, and what Pulse receives:

```text
Please refund order 1182 to card 4242 4242 4242 4242 and confirm to jane.doe@example.com or +1 202 555 0143.
Please refund order 1182 to card <card:ffccijkmpd> and confirm to <email:onjkeoikol> or <phone:pcpcoccmao>.
```

### Model Swap Simulator

<a href="https://heek1.github.io/pulse/projects/demo/models/swap/"><img src="docs/media/swap.gif" width="880" alt="The Model Swap page re-pricing a day of the demo's model calls on claude-haiku-5-5, gemini-2.5-flash, gpt-4.1-nano and claude-sonnet-5-5 in turn. Two rows of dots compare the recorded cost with the cost on the chosen model, with the saving and the latency underneath."></a>

### Budget Guard

<a href="https://heek1.github.io/pulse/projects/demo/budget/"><img src="docs/media/budget.gif" width="880" alt="The Budget Guard page on a Thursday evening in the demo: today's $140 budget is used up, and the day's chart shows spend climbing to the limit, with a cone of where it is likely to end. Moving along the chart shows what was spent by each hour. Then a request from that evening: its model call has a “Downgraded” badge, and its details say Budget Guard sent it to claude-haiku-5-5 instead of claude-sonnet-5-5 because the daily budget was used up."></a>

The demo's support assistant has $140 a day and pairs `claude-sonnet-5-5` with
`claude-haiku-5-5` and `gpt-4.1` with `gpt-5-mini`. On a busy weekday the money
runs out in the evening, and until midnight UTC its calls go to the cheaper
models. With the `block` policy your app decides what happens instead:

```python
try:
    reply = client.chat.completions.create(model="gpt-4.1", messages=messages)
except pulse.BudgetExceeded as error:  # error.period is "day" or "month"
    reply = cached_answer_or_apology(error)
```

### Alerts

<a href="https://heek1.github.io/pulse/projects/demo/alerts/"><img src="docs/media/alerts.gif" width="880" alt="The Alerts page during an incident in the demo: “Model errors is firing”, for 11 minutes, with the error rate at 21.95% against a line of 8%. Each rule card shows its last 30 days as a row of dots, red on the days it fired. Below, the firings table lists when each rule started and stopped firing. Then adding a rule: choosing p95 latency, a threshold of 8000 ms over 5 minutes and a webhook URL, and the form reads it back as “Fires when p95 latency above 8,000 ms over the last 5 minutes”."></a>

Each request carries `Pulse-Signature: t=<unix seconds>,v1=<HMAC-SHA256>`. Check
it over the raw body before you parse it:

```python
import hashlib, hmac, time

def verify(header: str, secret: str, body: bytes, tolerance: int = 300) -> bool:
    parts = [part.split("=", 1) for part in header.split(",") if "=" in part]
    timestamp = next((value for key, value in parts if key == "t"), "")
    if not timestamp.isdigit() or abs(time.time() - int(timestamp)) > tolerance:
        return False
    expected = hmac.new(secret.encode(), timestamp.encode() + b"." + body, hashlib.sha256).hexdigest()
    return any(hmac.compare_digest(expected, value) for key, value in parts if key == "v1")
```

The body, the other headers and a Node.js version are in the
[API reference](docs/api/dashboard.md#webhooks).

### Ask Pulse

<a href="https://heek1.github.io/pulse/projects/demo/ask/"><img src="docs/media/ask.gif" width="880" alt="Typing “most expensive traces tagged billing in the last 7 days” into Ask Pulse. The question becomes filters (list the traces, costliest first, last 7 days, tag billing) above the matching traces, and switching the order to slowest first lists them again."></a>

### Audit log

<a href="https://heek1.github.io/pulse/organizations/demo/#audit"><img src="docs/media/audit.gif" width="880" alt="Pressing “Verify the chain” in the audit log: the panel reads “Audit chain intact” with the newest hash, and the dots of the chain light up from the first entry to the newest."></a>

## The dashboard

<a href="https://heek1.github.io/pulse/projects/demo/traces/"><img src="docs/media/trace.gif" width="880" alt="Moving down the traces list with the J key, opening a request with Enter, and stepping through its waterfall: each step shows its duration, input and output."></a>

- **Traces** lists requests as they arrive, filtered by time, status, model,
  name, user, session, tag or what people thought of the answer. A request opens
  as a waterfall of its steps, each with its input, output, tokens and cost.
  **Export** downloads what the list shows as JSON Lines, with or without
  prompts and outputs, and the audit log records who took it. Owners can
  **Replay** a model call on another model or with an edited prompt, using the
  project's own provider key.
- **Sessions** puts the traces of one chat back together: how many there were,
  how long the chat took, what it cost, whether any of them failed and how
  people rated the answers. A session opens as a conversation, with what was
  asked and answered in each trace. Give the traces of a conversation the same
  `session_ref` (`sessionRef` in TypeScript, `SessionRef` in .NET); traces sent
  over OTLP are grouped by their `session.id`.
  [Try it in the demo](https://heek1.github.io/pulse/projects/demo/sessions/).
- **Users** adds up what each person's requests cost, how many failed and how the
  answers were rated, the costliest first, and says how much of the bill the
  costliest tenth make up. Name the person with `user_ref` (`userRef` in
  TypeScript, `UserRef` in .NET): your own id for them, never an email address.
  [Try it in the demo](https://heek1.github.io/pulse/projects/demo/users/).
- **Errors** gathers failures that are the same into one, whatever order number
  or id their messages carry: how often it happened, when it was first seen,
  whom it hit, and whether it is new. An error opens on its last traces, each at
  the step where it started.
  [Try it in the demo](https://heek1.github.io/pulse/projects/demo/errors/).
- **Models** shows what each model costs, how fast it answers (median and p95),
  how soon the first token of a streamed answer arrives and how often it fails,
  over the last hour, day, week or month.
- **Prompts** sets the versions of a prompt template side by side: calls,
  errors, the share of answers people found helpful, cost and tokens per call,
  median and p95 latency, and each evaluator's pass rate, with a sentence on
  what changed in the newest version.
  The SDKs mark each model call made inside `pulse.prompt` (`PulseSdk.Prompt`
  in .NET) with its prompt and version, and each version opens its traces.
- **Privacy Shield** shows what the SDK masked over the last day, week or
  month: each kind of personal data as a row of dots over time, and the span
  names where it entered the app.
- **Budget Guard** shows what a project has spent today and this month, and a
  cone of where spend is likely to end. Owners set the daily and monthly
  limits and what the SDK does once one is reached. A request's waterfall marks
  each call the guard warned about, downgraded or blocked.
- **Alerts** shows each rule with where it stands now and its last 30 days,
  when the rules fired and resolved, and every webhook request with its
  outcome. Owners add, change and turn off rules, send a test, and make a new
  signing secret, which is shown once.
- **Evals** shows each evaluator's pass rate over the last 7, 14 or 30 days,
  day by day and by model, and its latest failures, each linked to its call.
  Owners add rules, try them on recent calls first, check the last 7 days
  with one, and turn them off. They add judges with a criterion, a model, a
  share of calls and a daily limit; a judge's card shows its calls and cost
  and why it last left a call ungraded. A request's waterfall marks each call
  that failed a check. Below them stands what people thought: the share of
  rated answers that helped, day by day, and the latest comments.
- **Keyboard first.** `Ctrl K` (`⌘K`) jumps to any page, project or pasted
  trace id, `/` searches, `J` and `K` move through requests or steps, `Enter`
  opens, `←` and `→` fold a step, and `Esc` goes back.
- **Teams.** Sign in with GitHub. Organisations have owners and members, each
  project has its own API keys, and a key is shown once.

## Quick start

You need Docker. This downloads the newest release's images, for Intel and Arm,
and starts them.

```bash
git clone https://github.com/Heek1/pulse.git && cd pulse
make start FAKE_GITHUB=1
```

1. Open <http://localhost:3000>, choose **Sign in with GitHub** and pick a user.
   `FAKE_GITHUB=1` signs you in with a fake GitHub that only your machine can
   reach. For real accounts, put a GitHub OAuth App in `.env` (see
   [`.env.example`](.env.example)) and run `make start`.
2. Your first sign-in creates a project called `default`. Open its
   **Settings**, create an API key and copy it.
3. Send it traffic. `PULSE_API_KEY=pk_... make demo` sends the demo's support
   assistant: the last 24 hours, then each new request as it finishes
   ([simulator](examples/simulator)). From your own app:

   ```python
   import pulse
   from openai import OpenAI

   pulse.init(api_key="pk_...")  # or set PULSE_API_KEY
   client = pulse.wrap(OpenAI())  # every model call becomes a span
   ```

   Install the SDK with `pip install pulse-llm`. It also wraps Anthropic and
   Gemini clients and records your own steps; see the [SDK guide](sdk/python).
   On Node.js, the [TypeScript SDK](sdk/typescript) (`npm install pulse-llm`)
   does the same:

   ```ts
   import * as pulse from "pulse-llm";
   import OpenAI from "openai";

   pulse.init({ apiKey: "pk_..." }); // or set PULSE_API_KEY
   const openai = pulse.wrap(new OpenAI()); // every model call becomes a span
   ```

   If LangChain, LangGraph or the Vercel AI SDK makes your model calls, one line
   records them all: see [LangChain](sdk/python#langchain-and-langgraph) for
   Python, the [AI SDK](sdk/typescript#vercel-ai-sdk) and
   [LangChain](sdk/typescript#langchain-and-langgraph) for TypeScript, and two
   [examples](examples) that run without a model key.

   Any other language can post to the
   [ingest API](docs/api/ingest.md), and apps already instrumented with
   OpenTelemetry can point their OTLP exporter at `/v1/traces`, or at port 4317
   over gRPC; the GenAI
   semantic conventions become Pulse spans
   ([how](docs/api/ingest.md#opentelemetry-otlp)).

Without `make` (on Windows, for example), start the same stack with
`docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.fake-github.yml up -d --pull always --no-build --wait`.
To run the code you have checked out instead of a release, use `make up`, which
builds it; the first build takes a few minutes.

### Upgrading

```bash
# A backup, copied out of the container
docker compose exec postgres pg_dump -U pulse -Fc -f /tmp/pulse.dump pulse
docker compose cp postgres:/tmp/pulse.dump pulse.dump

git pull
make start  # or: docker compose up -d --pull always --no-build --wait
```

To stay on one version, name it in `.env`, for example `PULSE_VERSION=1.1.0`.
Each image is signed: `gh attestation verify
oci://ghcr.io/heek1/pulse-api:1.1.0 --repo Heek1/pulse` checks that this
repository's release workflow built it.

The database migrates before the API starts, and batches that were waiting in
the queue are stored by the new version. Migrations only go forward: to return
to an older version, restore the backup with `pg_restore`. The
[release notes](https://github.com/Heek1/pulse/releases) say what else changes,
such as new ports.

## How it works

```mermaid
flowchart LR
    APP["Your app<br/>Python or TypeScript SDK, or OpenTelemetry"] -- "batches of spans" --> API["Ingest API<br/>ASP.NET Core 10"]
    API -- "XADD" --> RS[("Redis Stream")]
    RS -- "consumer group" --> W["Worker<br/>.NET 10"]
    W -- "COPY, once per span" --> PG[("PostgreSQL 17<br/>daily partitions")]
    PG --> Q["Query API"]
    Q --> WEB["Dashboard<br/>Next.js"]
```

The ingest API never waits for the database. It checks the key, validates the
batch, puts it on a Redis Stream and answers `202`. Workers read the stream in
a consumer group and price each span from a model price table. They write
batches with `COPY` through a staging table, so a span sent twice is stored
once, and keep per-minute rollups for the charts. A batch that keeps failing
becomes a dead letter its project's owners can retry, and messages from a worker that crashed are
taken over by another. The dashboard reads through a query API that only ever
returns the projects you belong to.

On a laptop, one API and one worker take 20,000 spans a second with a p99 of
3 ms, and a second worker raises the ceiling to about 40,000; past that, ingest
refuses the excess with `429` instead of losing it. The
[load test](docs/LOAD-TEST.md) has the numbers and runs with `make load`.

Pulse observes itself too. Set an OTLP endpoint and the API and the worker send
their own traces and metrics to any OpenTelemetry backend, or to a project in
Pulse ([how](docs/OBSERVING-PULSE.md)).

The design is in [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md), and the
reasoning behind each choice is in [`docs/decisions/`](docs/decisions/). The
[docs site](https://heek1.github.io/pulse/docs/) has both, with the SDK and
API references, built from these same files; press `/` there to search them.

```
src/        .NET services: Pulse.Api, Pulse.Worker, Pulse.Core, Pulse.Data
tests/      unit tests, Testcontainers integration tests and the k6 load test
sdk/        the Python, TypeScript and .NET SDKs
web/        the Next.js dashboard, the landing page and the static demo
deploy/     Docker Compose files
examples/   the traffic simulator, and agents on LangGraph and the Vercel AI SDK
docs/       architecture, threat model, operations, API references and decision records
```

## Security

- **Keys are stored as Argon2id hashes.** Pulse keeps only a key's prefix and
  its hash. A key is shown once and can be revoked at any time.
- **Projects are kept apart.** The server works out which project a request
  may read from the key or your membership, never from the request alone. An
  adversarial test suite tries to cross that line on every change.
- **Limits on everything that comes in:** strict schemas, batches of at most
  1 MiB and 500 spans, and rate limits per key and per address. Behind a
  reverse proxy, the address is the client's, read only from proxies you list.
- **A locked-down dashboard:** a Content-Security-Policy with a new nonce for
  every page, session cookies that scripts cannot read, and CSRF checks on every
  change.
- **Personal data is masked in the SDK**, before it leaves your app.
- **Provider keys for Replay are encrypted at rest** with ASP.NET Data
  Protection. The browser only ever sees their last four characters. In
  production, give Pulse a certificate and the key ring is encrypted too, so a
  copy of the database alone opens nothing.
- **Webhooks and replays stay out of private networks.** Pulse sends them over
  HTTPS only, resolves the host itself, refuses private, loopback and
  link-local addresses unless the operator allows a network, connects to the
  address it checked, and follows no redirects. Each webhook is signed with its
  rule's own secret, which is stored encrypted.
- **A checked supply chain.** CodeQL, gitleaks and dependency review run on
  every pull request. Actions and dependencies are pinned, and Dependabot keeps
  them current. Containers are distroless, pinned by digest, and run as an
  unprivileged user.

The [threat model](docs/THREAT-MODEL.md) maps each threat to its mitigation and
status. To report a vulnerability, see [`SECURITY.md`](SECURITY.md).

## Roadmap

Every version's notes are on the [releases page](https://github.com/Heek1/pulse/releases).

- **v0.1.0:** the data path, the Python SDK with Privacy Shield, the dashboard
  with Traces, Models and the Heartbeat, the traffic simulator and the live demo.
- **v1.0.0:** the Privacy Shield page, the Model Swap Simulator, the audit log,
  Budget Guard, Ask Pulse, Replay, live updates pushed over SignalR, alerts with
  signed webhooks, OTLP ingest with the GenAI semantic conventions, export and
  project deletion, a TypeScript SDK, Pulse observing itself with OpenTelemetry,
  and a published [load test](docs/LOAD-TEST.md).
- **v1.1.0:** Evals with rules and model judges, prompt versions compared side by
  side, sessions read as conversations, what users thought of the answers, what
  each user costs, what the prompt cache saved, failed batches an owner can
  retry, OTLP over gRPC, a .NET SDK, and a docs site built from this repository
  and searched in the browser.
- **Next:** the .NET SDK on NuGet, once the maintainer's account is set up.

## Contributing

See [`CONTRIBUTING.md`](CONTRIBUTING.md).

## Licence

[MIT](LICENSE) © 2026 Vladyslav Yuzevych
