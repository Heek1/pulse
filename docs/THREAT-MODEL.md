# Pulse threat model

- **Version:** 3 (2026-12-24), reviewed row by row for v1.1.0; version 2
  (2026-12-08) was the review for v1.0.0, and version 1 (2026-12-02) was
  written at the start of Milestone 1
- **Method:** STRIDE per component, then mitigations mapped to where they are
  implemented and how they are tested
- **Keep current:** every pull request that adds an endpoint, a data store, an
  outbound call or a new kind of secret updates this document

Status legend: ✅ implemented and tested · 🔨 in progress · 🗓 planned (milestone)

---

## 1. What we protect

| Asset | Why it matters | Where it lives |
|---|---|---|
| **Trace content** (prompts, outputs, tool arguments) | Can contain customer PII, secrets pasted into prompts, business data | SDK memory → ingest → Redis stream → `spans.input/output` |
| **Ingest API keys** (`pk_…`) | Let anyone write data into a project and spend its rate budget | Customer apps; Pulse stores prefix + Argon2id hash only |
| **Provider API keys** (Replay, judges) | Spend the customer's money at OpenAI / Anthropic / Google | Encrypted at rest (ASP.NET Data Protection), server-side only |
| **Ask Pulse's Anthropic key** (optional) | Spends the operator's money at Anthropic | API configuration only (`Pulse:Ask:AnthropicApiKey`), never sent to the browser or logged |
| **Dashboard sessions** | Full read access to a tenant's traces and settings | Browser cookie (HttpOnly) |
| **Tenant boundaries** | One organisation must never see another's data | Every query scoped by `project_id` |
| **Budgets, guard policy, alert rules, evaluators** | Changing them can block a customer's production traffic, silence alerts or spend provider credits | PostgreSQL, audit-logged |
| **Audit log integrity** | Evidence of who changed what | Hash-chained table |
| **Ingest availability** | If ingest is slow, SDK buffers grow; if down, data is lost after retries | API + Redis |
| **Build and release pipeline** | A compromised build ships malicious SDKs to every customer | GitHub Actions, package registries |

## 2. Actors

- **Legitimate SDK** in a customer application (holds one project's API key).
- **Dashboard user** signed in with GitHub, member of one or more organisations.
- **External attacker** on the internet with no credentials.
- **Attacker with a leaked API key** for one project.
- **Malicious or compromised tenant** with valid credentials who targets other tenants.
- **Prompt injector:** anyone who can put text into an LLM conversation that a
  customer's app later traces (end users of the customer's product).
- **Compromised dependency or CI action.**

## 3. Trust boundaries

```mermaid
flowchart LR
    subgraph Customer["Customer infrastructure (untrusted to Pulse)"]
        APP["App + SDK"]
    end
    subgraph Internet["Internet"]
        BROWSER["Browser"]
        GH["GitHub OAuth"]
        PROV["Model providers"]
        HOOK["Webhook receivers"]
    end
    subgraph Pulse["Pulse deployment"]
        API["Ingest / Query API"]
        WEB["Dashboard"]
        subgraph Internal["Internal network"]
            REDIS[("Redis")]
            PG[("PostgreSQL")]
            WORKER["Worker"]
        end
    end
    APP -- "TB1: HTTPS + API key" --> API
    BROWSER -- "TB2: HTTPS + session cookie" --> WEB
    WEB --> API
    API -- "TB3" --> REDIS
    API --> PG
    WORKER --> REDIS
    WORKER --> PG
    WORKER -- "TB4: outbound HTTPS" --> HOOK
    API -- "TB4: outbound HTTPS (Replay)" --> PROV
    WORKER -- "TB4: outbound HTTPS (judges)" --> PROV
    API -- "TB5: OAuth" --> GH
```

- **TB1** SDK → ingest: everything in a span batch is attacker-controllable.
- **TB2** browser → dashboard/query API: classic web boundary (CSRF, XSS, session theft).
- **TB3** API/worker → Redis/PostgreSQL: internal; still authenticated, never exposed publicly.
- **TB4** Pulse → third parties: outbound requests to URLs or providers chosen by tenants (SSRF risk).
- **TB5** Pulse ↔ GitHub OAuth: identity provider.

## 4. STRIDE by component

### 4.1 SDKs (Python, TypeScript, .NET)

| | Threat | Mitigation | Status |
|---|---|---|---|
| **I** | Sensitive prompt content leaves the customer's app | Privacy Shield masks emails, phones, IBANs, Luhn-valid cards, API keys, JWTs and custom patterns *before* sending, on by default (decision 0014); `capture_content=False` sends metadata only | ✅ Python SDK (M2), TypeScript SDK (M6), .NET SDK (after 1.0, decision 0045) |
| **I** | Masked values become unlinkable, making debugging impossible — pressure to disable masking | Deterministic HMAC placeholders (same email → same token) under a key that never leaves the app, so placeholders cannot be brute-forced from stored traces | ✅ M2 |
| **D** | Pulse outage or slowness breaks or slows the customer's app | Background sender, bounded queue, never blocks the caller, every SDK error caught; fail-open by default | ✅ Python SDK (M2), TypeScript SDK (M6), .NET SDK (after 1.0, decision 0045) |
| **T** | Budget Guard state fetched from Pulse is tampered with to block traffic | Fetched over HTTPS with the project key from `GET /v1/guard`, which serves only what the worker evaluated for that key's project; only owners change budgets, and every change is audited (decision 0026); the SDK fetches in the background, never waits for it, and fails open unless `guard_on_error="closed"` (Python), `guardOnError: "closed"` (TypeScript) or `GuardOnError = GuardFailureMode.Closed` (.NET) | ✅ API and Python SDK (M5); TypeScript SDK (0.3.0, decision 0032); .NET SDK (after 1.0, decision 0045) |
| **I** | The .NET SDK sits in the HTTP pipeline, where the provider's key passes by | `PulseHandler` records the request's and response's bodies, the model and the provider's name; headers and query strings, where the key travels, are never recorded, and requests that are not model calls pass through unread (decision 0045, `HandlerTests`) | ✅ after 1.0 |
| **I** | The framework integrations are handed everything LangChain or the Vercel AI SDK passes around, credentials included | They record prompts, answers, tool input and output, and a fixed list of model parameters, through the same Privacy Shield; request headers and other settings are never recorded, and the AI SDK's `recordInputs` and `recordOutputs` are respected (decision 0056, `test_langchain.py`, `ai-sdk.test.ts`, `langchain.test.ts`) | ✅ after 1.1 |
| **S** | Key embedded in client-side code (browser) | Every SDK README says keys belong on servers, and the TypeScript SDK targets Node.js, not browsers (decision 0032); a key writes spans and feedback and reads its project's guard state (state, policy, and the deciding period's spend and limit), nothing else; a leaked key is revoked in the project's settings and stops at once (decision 0037) | ✅ M6 |

### 4.2 Ingest API (`POST /v1/spans`, `POST /v1/traces`, `POST /v1/feedback`, `GET /v1/guard`, OTLP over gRPC)

| | Threat | Mitigation | Status |
|---|---|---|---|
| **S** | Forged or guessed API keys | `pk_<prefix>_<secret>`, 256-bit secret, Argon2id hash, constant-time comparison, prefix lookup (decision 0009) | ✅ M1 |
| **S** | Brute force of keys | Per-IP rate limit on authentication failures; keys high-entropy | ✅ M1 (decision 0010) |
| **S** | A client forges `X-Forwarded-For` to spread guesses or traffic over made-up addresses, or behind a proxy every client shares one budget | Forwarded headers are ignored unless the operator lists the proxies in front of the API; then the client is the first address from the right that is not a listed proxy, so addresses a client writes itself are never reached; a list that does not parse stops the API from starting (decision 0038, `TrustedProxyTests`) | ✅ M6 |
| **T** | Batch claims another project's `project_id` | `project_id` is taken **only** from the authenticated key; any client-supplied project field is rejected | ✅ M1 (decision 0010) |
| **R** | Tenant denies sending data | Accepted spans are stored under the key's project, and Pulse's own metrics count them (`pulse.ingest.spans`, decision 0034); `last_used_at` per key | ✅ M1, M6 (counted per project, not per key) |
| **I** | Error messages reveal internals | Problem-details errors with stable codes, no stack traces; health endpoints expose status only | ✅ health (M0), ingest (M1) |
| **D** | Oversized or compressed-bomb batches exhaust memory | ≤ 1 MB compressed and decompressed, ≤ 500 spans, streaming decompression with a hard limit, per-field size caps, unknown fields rejected | ✅ M1 (decision 0010) |
| **D** | Crafted OTLP protobuf (lengths past the end, deep nesting, huge counts) crashes or exhausts the parser | Hand-written reader over a bounded buffer: every length checked against what remains, groups and unknown wire types refused, 4 MiB before and after gzip, ≤ 2,000 spans, ≤ 128 attributes and events per span, values nested ≤ 8 deep; malformed input is `400`; tested with truncated and malformed bodies (decision 0030, `OtlpTracesTests`) | ✅ M6 |
| **D** | Crafted gRPC framing (a length past 4 MiB, several messages, a compressed flag without an encoding, a gzip bomb) exhausts memory | The declared length is checked before the message is read, the body may not exceed 4 MiB and two prefixes, gzip is read through a hard 4 MiB limit, a call carries one message, then the same protobuf reader; bad framing is `INVALID_ARGUMENT` (decision 0043, `OtlpGrpcIngestTests`, `GrpcWireTests`) | ✅ after 1.0 |
| **S** | The gRPC port skips authentication or the rate limits | It is the same application on a second Kestrel endpoint: the same middleware, `ApiKeyAuthenticationHandler`, `Ingest` policy and token buckets; other routes answer there with their own authentication too. A failed key is `UNAUTHENTICATED`, throttling `RESOURCE_EXHAUSTED` (decision 0043, `OtlpGrpcIngestTests`) | ✅ after 1.0 |
| **D** | HTTP/2 abuse on the gRPC port (stream floods, rapid reset, large header lists) | Kestrel's HTTP/2 limits on concurrent streams and header sizes, and its defence against rapid reset; Compose binds the port to 127.0.0.1, and beyond one machine it sits behind the operator's TLS proxy (decision 0043) | ✅ after 1.0 |
| **T** | Feedback is written to another project's trace, or a trace id is probed through it | The project comes only from the key, and feedback is stored and read under it; `204` is the answer whether or not the trace exists (decision 0051, `FeedbackApiTests`) | ✅ after 1.0 |
| **D** | A flood of feedback fills the database | Its own token buckets per key and per IP; a body of at most 64 KiB, a comment of at most 2,000 characters; one row per trace, deleted after the project's retention (decision 0051) | ✅ after 1.0 |
| **I** | The AI SDK's OpenTelemetry spans carry the app's request headers, where keys and cookies are | `ai.request.headers.*` is dropped before a span is queued (decision 0056, `GenAiSpansTests`) | ✅ after 1.1 |
| **T** | OTLP spans claim another project through resource attributes | As for `/v1/spans`: the project comes only from the key; attributes are data and never select a project | ✅ M6 (decision 0030) |
| **D** | Flood from one key or IP | Redis token bucket per key and per IP, `429` + `Retry-After` | ✅ M1 (decision 0010) |
| **D** | Workers fall behind, stream grows without bound | Stream length limit → `429` backpressure (SDK keeps the batch and retries) | ✅ M1 (decision 0010) |
| **D** | Every app process polls the guard state and loads the database | `GET /v1/guard` reads one Redis key and never PostgreSQL; its own token buckets per key and per IP; the worker evaluates each budget once per 30 seconds whatever the number of callers | ✅ M5 (decision 0026) |
| **E** | Revoked key keeps working | The instance that revokes a key, or deletes its project, forgets it at once and announces it on a Redis channel, so every API instance drops its cached verification immediately; without Redis (which ingest needs anyway) the 60-second cache still bounds it (decision 0037, `ManagementApiTests`, `ApiKeyTests`) | ✅ M1, instant in M6 |

### 4.3 Redis (stream, pub/sub, rate limits)

| | Threat | Mitigation | Status |
|---|---|---|---|
| **S/E** | Unauthenticated access to Redis | `requirepass`, never published beyond the internal network (Compose binds to `127.0.0.1`) | ✅ M0 |
| **T** | Poison message blocks the consumer group | Validation at ingest; after 3 data failures the worker keeps the entry as a dead letter of its project and acknowledges it (decisions 0012, 0041) | ✅ M1, per project after 1.0 |
| **D** | Redis restart loses accepted spans | Append-only file enabled; entries acknowledged only after the PostgreSQL commit | ✅ AOF (M0), ack after commit (M1, decision 0011) |
| **I** | Live events leak across tenants | Announcements carry only trace ids, times and counts (no names, models, content or cost); SignalR groups keyed by `project_id`, membership checked on `Watch` as in the query API, connections closed after 10 minutes so access is checked again (decision 0027, `LiveHubTests`) | ✅ M5 |

### 4.4 Worker

| | Threat | Mitigation | Status |
|---|---|---|---|
| **T** | Replayed or duplicated entries double-count cost | Idempotent writes: `(project_id, span_id, started_at)` key, `ON CONFLICT DO NOTHING` via staging table | ✅ M1 (decisions 0008, 0011) |
| **T** | Crafted span content breaks SQL | Binary `COPY` and parameterised statements only; no string-built SQL | ✅ M1 |
| **I** | Dead letters keep span content past the project's retention, or after the project is deleted | A dead letter belongs to its project in PostgreSQL, expires with the project's retention and at most 7 days from receipt, and is deleted with the project; an entry with no project is logged and dropped, never kept (decision 0041, `DeadLetterStoreTests`) | ✅ after 1.0 |
| **D** | A flood of bad batches fills the database with dead letters | At most 1,000 per project, later ones only counted; at most 1,000 characters of error each; the body is the batch ingest already limited to 1 MB (decision 0041) | ✅ after 1.0 |
| **D** | A crafted rule pattern stalls the transaction that stores a batch | Patterns are at most 300 characters, checked when saved, and run on .NET's non-backtracking engine, whose time grows linearly with the reply, with a one-second timeout as a guard (decision 0044) | ✅ after 1.0 |
| **D** | Crash loses in-flight work | Acknowledge after commit; `XAUTOCLAIM` re-delivers pending entries to a live worker | ✅ M1 (decisions 0011, 0012) |
| **S/I** | Alert webhooks used for SSRF into the internal network | HTTPS only, checked on save and before every attempt; the worker resolves the host itself and refuses it if any address is private, loopback, link-local (metadata), shared, multicast, documentation or reserved, IPv4-mapped and NAT64 addresses included; connects to the address it checked (no DNS rebinding); no proxy, no redirects, 5 s connect and 10 s total timeouts, 16 KiB body, response body never read; private networks only when listed in `Pulse:Alerts:AllowedNetworks` (decision 0028, `WebhookAddressPolicyTests`, `WebhookDeliveriesTests`) | ✅ M5 |
| **S** | Receivers cannot tell real webhooks from forged ones | `Pulse-Signature: t=…,v1=…`, HMAC-SHA256 over `"<t>." + body` with a per-rule secret (32 random bytes, encrypted at rest with Data Protection); receivers compare in constant time and refuse timestamps older than five minutes; `Pulse-Delivery` lets them drop a retry they already handled (decision 0028, `WebhookSignatureTests`) | ✅ M5 |

### 4.5 PostgreSQL

| | Threat | Mitigation | Status |
|---|---|---|---|
| **I** | Cross-tenant reads | Every query takes `project_id` derived from key or membership; repository methods require it; an adversarial integration suite tries cross-tenant reads/writes and must fail closed | ✅ write path (M1, `TenantIsolationTests`), read path (M3, `QueryApiTests.Outsiders_SeeNothing_AndMembersRead`) |
| **T** | SQL injection | EF Core / Npgsql parameters only; trace filters are a typed record turned into constant SQL fragments with every value a parameter, `LIKE` wildcards escaped (decision 0017); sort orders are fixed fragments chosen from an enum; Ask Pulse compiles to the same typed filter, never SQL (decision 0023) | ✅ M1, M3, Ask Pulse (M5) |
| **I** | Retained data outlives its purpose | Per-project retention classes (1/7/30/90 days) enforced by dropping daily partitions hourly (decision 0008); an export so data can be kept elsewhere before it expires (decision 0031); owners delete a project with its slug as confirmation: its keys, budget, alerts and provider keys go at once, spans still on their way are dropped, and the workers remove its telemetry in batches (decision 0037, `ProjectPurgerTests`) | ✅ partitions (M1), export and delete (M6) |
| **D** | Unbounded queries | Every telemetry query is time-bounded (at most 92 days) with storage-day slack for partition pruning, keyset pages of at most 100 traces, at most 2 000 spans per trace response, span content one span at a time, metrics from per-minute rollups (at most 500 points per series), 15-second command timeouts (decision 0017) | ✅ M3 |
| **R** | Admin changes cannot be attributed | Hash-chained audit log per organisation, written in the same transaction as each change to members, projects, keys, budgets, alert rules, evaluators and provider keys, and each replay before it calls the provider; members read and verify it (decision 0024) | ✅ M5 |
| **T** | The audit log is edited to hide a change | Each entry holds the SHA-256 of the one before and a head row tracks the newest entry, so a changed, removed or reordered entry shows at the first broken link; a trigger refuses `UPDATE`, `DELETE` and `TRUNCATE`; the head hash can be copied elsewhere, and each browser that verifies the chain remembers the newest hash it saw and warns if that entry later differs, to detect a consistent rewrite of the whole chain | ✅ M5 (rewrite by a database owner: detectable only against a copied head) |

### 4.6 Query API, SignalR and dashboard

| | Threat | Mitigation | Status |
|---|---|---|---|
| **S** | Session theft or fixation | GitHub OAuth (code + PKCE, no scopes); random 256-bit session token in a `__Host-`, `Secure`, `HttpOnly`, `SameSite=Lax` cookie; only its SHA-256 is stored; new token at every sign-in, the presented one deleted; 7-day idle and 30-day absolute expiry; sign-out deletes the session (decision 0015, `DashboardAuthTests`) | ✅ M3 |
| **S** | Login CSRF or a forged OAuth callback signs a victim into the attacker's account | `state` bound to a correlation cookie (a callback from another browser fails), PKCE, redirect URI built from configured `Pulse:Auth:PublicUrl` only, local-path-only return URLs | ✅ M3 |
| **T** | CSRF on state-changing endpoints | Session-bound token (HMAC of the session secret) in `X-CSRF-Token` on every non-GET dashboard endpoint, Fetch Metadata (`Sec-Fetch-Site` must be `same-origin`), `SameSite=Lax` | ✅ M3 |
| **T/I** | XSS via trace content (prompts and feedback comments are attacker-controlled text) | Trace content rendered as text only (React escaping, no `dangerouslySetInnerHTML` anywhere in the dashboard); strict CSP with a fresh nonce per response and `'strict-dynamic'`; `frame-ancestors 'none'` (`security.test.ts`) | ✅ M3 |
| **I** | Dead letters show span content to members, or let one project read or retry another's | The list carries the error, counts and up to five span names, never the body; retry and delete are owner-only and scoped to the project in the route; retries go through the ingest backlog limit (decision 0041, `DeadLetterApiTests`) | ✅ after 1.0 |
| **I** | API keys or provider keys shown again or sent to the browser | Ingest keys shown once in the creation response, lists show the prefix only (`ManagementApiTests`); provider keys never leave the server, answers carry their last four characters only (`ProviderKeyApiTests`) | ✅ ingest keys (M3), provider keys (M6) |
| **E** | Member performs owner-only actions | Role checks (`owner`/`member`) on every administrative endpoint; the last owner cannot be removed or demoted, under a row lock (decision 0016, `ManagementApiTests`) | ✅ M3 |
| **E/I** | Ids in URLs reach another tenant's organisation, project, key or member | Every request resolves the user's membership from the URL's organisation or project; non-members get `404` like unknown ids; keys and members are looked up inside that scope only (decision 0016, `ManagementApiTests.Outsiders_GetNotFoundForEverything`); trace and span ids are looked up only inside the project that passed the check, and a forged cursor only moves a position (decision 0017, `QueryApiTests.Outsiders_SeeNothing_AndMembersRead`); sessions, users, prompt versions and errors are looked up the same way, so two projects that use the same name never meet (`SessionApiTests`, `UserApiTests`, `PromptApiTests`, `ErrorApiTests`) | ✅ M3, sessions, users and prompts after 1.0, errors after 1.1 |
| **I** | Clickjacking, MIME sniffing, referrer leaks, cached personal data | API: `no-store`, `nosniff`, `X-Frame-Options: DENY`, `default-src 'none'; frame-ancestors 'none'`, `no-referrer`, HSTS on https. Dashboard pages: nonce CSP, `Permissions-Policy` | ✅ API and dashboard pages (M3) |
| **S/I** | Another site opens the live stream with a visitor's cookie (cross-site WebSocket hijacking) | `SameSite=Lax` keeps the cookie off cross-site handshakes; the hub also refuses any `Origin` other than `Pulse:Auth:PublicUrl` and any `Sec-Fetch-Site` of `same-site` or `cross-site` (decision 0027, `LiveHubTests`) | ✅ M5 |
| **D** | Live view floods the browser or the API | Updates merged per project and sent at most every 250 ms, naming at most 100 traces; clients may send 1 KiB per message, watch 4 projects per connection and hold 8 connections per user; the dashboard re-reads at most once a second (decision 0027) | ✅ M5 |
| **I** | Webhook signing secrets or tokens in webhook URLs leak to members or the audit log | A rule's secret is shown once, when created or rotated, and stored encrypted with Data Protection; the full webhook URL goes to owners only, members and audit entries see its host (decision 0028, `AlertApiTests`) | ✅ M5 |
| **D** | Owners turn alert tests into a stream of outbound requests | At most 20 rules per project and 5 tests per rule an hour; tests are queued, and sent by the workers through the same fenced client as alerts (decision 0028) | ✅ M5 |
| **D** | Model swap simulations (a month of raw spans) tie up the database | Members only; at most 31 days, pruned to the window's storage days; one grouped pass with a 30-second statement timeout (decision 0022) | ✅ M5 |
| **I/R** | A member quietly exports a project's prompts, or another site triggers an export with a visitor's cookie | Exports are members-only like every read, each one is appended to the tamper-evident audit log as `data.exported` (window, filters, whether content was included) before the file starts; requests with `Sec-Fetch-Site` `same-site` or `cross-site` are refused; `content=false` exports leave prompts and outputs out in the query itself (decision 0031, `ExportApiTests`) | ✅ M6 |
| **D** | Exports tie up the API or the database | 3 exports a minute per user; at most 92 days and 10,000 traces per request (a cursor continues); rows streamed to the response, one trace held at a time; five-minute command timeout (decision 0031) | ✅ M6 |
| **D** | Sorted trace lists and trace totals read every trace in the window | Members only; at most 92 days, pruned to the window's storage days; at most 100 rows; 15-second command timeout (decision 0023) | ✅ M5 |
| **D** | The Sessions and Users pages add up every trace in the window | Members only; at most 92 days, pruned to the window's storage days; at most 100 sessions or users a page, 50 turns of a session at a time, each turn's texts cut to 2,000 characters; prompt versions come from hourly rollups, at most 50 prompts with 20 versions each; 15-second command timeouts (decisions 0048, 0049, 0052) | ✅ after 1.0 |
| **D** | The Errors page groups every failure in the window, and an error message is text an attacker can shape | Members only; a partial index holds the failed spans alone; 15-second command timeout; the worker reads a message once, without regular expressions, and only its first line, to tell which error it is (decision 0055, `ErrorApiTests`, `ErrorFingerprintTests`) | ✅ after 1.1 |
| **I** | The Users page shows who a customer's users are | Pulse knows a user only by the ref the app sent and keeps no profile of them; Privacy Shield masks an email address or phone number sent as a ref before it leaves the app, and the docs ask for an internal id; members only (decision 0052) | ✅ after 1.0 |
| **E** | A member changes what is checked, or spends the project's provider credits with a judge | Only owners add, change and remove evaluators and check recent calls, and each change is audited; members preview rules, never a judge (decision 0044, `EvaluatorApiTests`) | ✅ after 1.0 |
| **D** | Previews and checks of recent calls tie up the API | At most 20 calls a preview and 500 a check, from the last 7 days; at most 20 evaluators per project; the same non-backtracking patterns as in the worker; 15-second command timeouts (decision 0044) | ✅ after 1.0 |

### 4.7 Ask Pulse (natural-language queries)

| | Threat | Mitigation | Status |
|---|---|---|---|
| **T/E** | Prompt injection makes the model emit a harmful query | The model only ever sees the query fields, the priced model names and the user's question, marked off as data — **never trace content**, which a test checks against the whole request. Its output is constrained to a JSON schema, then validated on the server against the allow-list of fields and limits (unknown fields are errors, an invalid answer is never used) and again in the dashboard, and run through the normal parameterised query layer scoped to the user's project (decision 0029) | ✅ M5 |
| **T** | A crafted question widens the query beyond the project or the allow-list | The rule-based parser runs in the browser and can only produce the typed query; the dashboard validates it against the allow-list of fields and values, and the API validates every parameter again and scopes it to a project the caller belongs to (decision 0023) | ✅ M5 |
| **I** | Question text sent to a third-party model | Off unless the operator sets `Pulse:Ask:AnthropicApiKey`; the rule-based parser runs in the browser with no model. With a key, only the question and model names go to Anthropic, the Ask page says questions are read by Claude, and questions are never logged (decision 0029) | ✅ M5 |
| **D** | Signed-in users run up the operator's Anthropic bill | Members of a project only; questions of at most 300 characters; Redis token buckets per user (10 a minute) and for the whole instance (120 a minute), shared by every API instance; effort `low`; at most 30 seconds a question, retry included (decision 0029) | ✅ M5 |

### 4.8 Replay and judges (calls to a provider with the project's key)

| | Threat | Mitigation | Status |
|---|---|---|---|
| **I** | Provider keys stolen from the database | Encrypted at rest with ASP.NET Data Protection (key ring outside the table), each ciphertext bound to its project and provider; never logged, never returned to clients (only the last four characters); set and removed by owners, audited without the key (decision 0035). With the operator's certificate the ring's own keys are encrypted before they are stored, so a copy of the database without it opens nothing (decision 0039, `KeyRingCertificateTests`) | ✅ M6 |
| **D** | Replay abused to burn the customer's provider credits | Owner-only; at most 10 replays a minute per project and 60 for the instance; token limit capped at 8,192; no retries; each run audit-logged before the call goes out; replays are not recorded as spans, so they cannot trip budgets or alerts (decision 0035) | ✅ M6 |
| **S** | Replay used as an SSRF proxy | Two fixed endpoints (`api.openai.com`, `api.anthropic.com`); nothing in a request chooses where a call goes; the webhook fence resolves the host and refuses private, loopback, link-local and reserved addresses, with no proxy or redirects (decisions 0028, 0035) | ✅ M6 |
| **I** | A provider's error echoes the key or the prompt back to the browser or the logs | Provider error bodies are never passed on: each failure maps to one of Pulse's own messages; logs carry the provider, model and kind of failure only; answers over 1 MiB are refused (decision 0035) | ✅ M6 |
| **D** | Judges burn the customer's provider credits | A judge grades a sample (1 to 100 % of matching calls) and at most its daily limit (1 to 10,000 calls). Each call is counted against the limit in one atomic statement before it is made, and the writer queues no more than the limit leaves. Answers are capped at 1,024 tokens; only a rate limit, a timeout or an outage is retried, at most 3 times, giving its slot back; grading calls are not recorded as spans, so they cannot trip budgets or alerts (decision 0044) | ✅ after 1.0 |
| **T** | Trace content steers a judge's verdict (prompt injection) | Pulse's fixed instructions are the system prompt; the criterion, the conversation and the reply go in tagged sections the instructions call material, not instructions, and a closing tag inside them is broken up. Only a JSON verdict and a reason of at most 500 characters are read from the answer; anything else stores no result. At worst one call gets a wrong verdict: the judge has no tools, and its reason is stored and shown as text (decision 0044) | ✅ after 1.0 |
| **I** | Trace content sent to a third party without the owner's say | Nothing is graded until an owner adds a judge; only the sampled calls go, only to the provider the owner picked, with the project's own key, through Replay's two fixed endpoints and fence; logs carry the evaluator, provider, model and kind of failure only (decision 0044) | ✅ after 1.0 |

### 4.9 Build, release and supply chain

| | Threat | Mitigation | Status |
|---|---|---|---|
| **T** | Compromised or retagged GitHub Action | Actions pinned by commit SHA; Dependabot updates; least-privilege `permissions`; `persist-credentials: false` | ✅ M0 |
| **T** | Malicious or vulnerable dependency | Central package versions, committed lockfiles, locked-mode restore in CI, dependency review (vulnerabilities + licences), CodeQL | ✅ M0 |
| **I** | Secrets committed to the repository | gitleaks over full history on every PR and push; GitHub secret scanning with push protection | ✅ M0 |
| **T** | Tampered tool binaries in CI | gitleaks and actionlint downloaded with SHA-256 verification | ✅ M0 |
| **E** | Container breakout or privilege escalation | Distroless chiseled images, non-root UID, read-only root filesystem, all capabilities dropped, `no-new-privileges`; asserted in CI | ✅ M0 |
| **T** | Malicious SDK release | Publishing only from a release tag through `publish-sdks.yml`: the build job runs with read-only permissions, and the publish job alone can mint an OIDC token, in an environment that accepts only that SDK's release tags (on PyPI it also waits for the maintainer's approval); trusted publishing with PyPI attestations and npm provenance, no registry token stored (decision 0033). On npm the workflow can only stage a version, which goes live after a maintainer approves it with 2FA, and the package refuses tokens (decision 0040). On NuGet the token is exchanged for a key that lasts an hour, the job waits for the maintainer's approval, and nothing is pushed before GitHub has signed where the assembly was built (decision 0046) | ✅ workflow and trusted publishers on PyPI and npm (M6); NuGet workflow ready, nothing published yet |
| **T** | Malicious container image | Images come only from a release tag through `publish-images.yml`. The job that compiles the source can only read; the publish job alone can write packages, runs no project code and uses the token GitHub gives it for that run. Each image has a GitHub attestation of the workflow and commit it was built from, checked with `gh attestation verify` (decision 0053) | ✅ after 1.1 |

### 4.10 Pulse's own telemetry

| | Threat | Mitigation | Status |
|---|---|---|---|
| **I** | Self-telemetry carries tenant data to the telemetry backend | Off unless the operator sets an OTLP endpoint. Spans hold routes, ids, SQL text without parameter values, status codes, durations, and the Ask Pulse model's name and token counts; never trace content, questions, keys, cookies or headers; the instrumentation redacts query-string values (decision 0034) | ✅ M6 |
| **D** | Self-observation feeds itself: each export is traced and exported, and the worker's storage of Pulse's spans is traced and stored | Requests from Pulse's exporter (user agent `Pulse-Self-Telemetry`) and the health probes are not traced; client spans that would start a trace are dropped, so the worker's storage commands never are; storage is described by metrics only; tested end to end (`SelfTelemetryTests`) | ✅ M6 |
| **R** | A client sends the self-telemetry user agent to keep its requests out of Pulse's own traces | Only the span is skipped: the request is still authenticated, rate-limited and counted in the metrics | ✅ accepted (decision 0034) |
| **I** | The key in `OTEL_EXPORTER_OTLP_HEADERS` leaks | Read from the environment (`.env` is git-ignored) by the OpenTelemetry SDK; Pulse never logs it | ✅ M6 |

### 4.11 Public site (the live demo and the docs on GitHub Pages)

| | Threat | Mitigation | Status |
|---|---|---|---|
| **T** | Markdown in the repository carries a script into the docs pages | The pages are built from `main` only, by a job that can read the repository and nothing else; Pulse's own reader turns Markdown into React elements, no HTML string is ever inserted and HTML in Markdown shows as text; only web and mail addresses become links, so `javascript:` stays text; search results are text too (decisions 0047, 0050, `markdown.test.ts`, `catalog.test.ts`) | ✅ after 1.0 |
| **I** | The demo shows real data, or a visitor types a secret into it | Every trace is simulated in the browser, from a seed for each minute; the site has no API, no sign-in and no cookies, and what a visitor changes stays in their browser (decision 0021) | ✅ M4 |

## 5. Assumptions and out of scope

- TLS termination is provided by the hosting platform or a reverse proxy in front
  of the API; Pulse services speak plain HTTP inside the deployment.
- PostgreSQL and Redis are never reachable from the internet.
- A tenant fully controls what its own SDK sends; Pulse protects *other*
  tenants and Pulse itself from that data, not a tenant from itself (beyond
  Privacy Shield).
- Volumetric DDoS protection belongs to the hosting edge, not to Pulse.

## 6. Residual risks

| Risk | Why it remains | Plan |
|---|---|---|
| Privacy Shield is pattern-based | Free-text PII (names, addresses) is not reliably detectable with patterns | Document clearly; `capture_content=False` for strict environments |
| Requests through the dashboard's own server count against its address | It passes on whatever `X-Forwarded-For` the browser sent, so it cannot be a trusted proxy (decision 0038) | Apps send to the API directly, not through the dashboard's origin |
| Without a certificate, the Data Protection key ring is stored in clear next to the provider keys and webhook secrets it encrypts | The certificate is the operator's to make and keep; requiring one would stop `make up` from working out of the box | Set `PULSE_KEY_RING_CERTIFICATE` in production; the README and `.env.example` say so (decision 0039) |
| Hourly and per-minute rollups outlive the spans they count | They keep a project's history past its retention: counts, costs and the names of models, prompts, spans and masked kinds, never content; an app that sends a new model or prompt version with every call adds a row each time | Deleted with the project; ingest limits bound the rate, and the docs ask for versions that name a template (decision 0048) |
| Trace content is stored in PostgreSQL `jsonb` unencrypted | Encrypting at rest per column breaks search and adds key management | Rely on disk encryption of the managed database; retention by partition drop |
