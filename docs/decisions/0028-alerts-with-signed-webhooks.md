# 0028. Alerts with signed webhooks

- **Status:** accepted
- **Date:** 2026-12-06

## Context

Pulse shows what happened; it should also say so when nobody is looking.
Teams ask for two kinds of alert: "error rate above 3 % for ten minutes" and
"more than $5 an hour". Both read the per-minute rollups the dashboard already
uses, so an alert is a threshold on a number Pulse computes anyway.

The alert has to reach a system the team already watches, and the generic way
is a webhook: an HTTPS request to a URL the team chooses. That is also the most
dangerous thing Pulse can do. A URL chosen by a tenant, fetched by a server
inside someone's network, is a classic server-side request forgery: it can
reach `localhost`, the cloud metadata service at `169.254.169.254`, a database
on `10.0.0.5`, or a hostname that resolves to a public address when it is
checked and a private one when it is fetched. Receivers in turn need to know a
request really came from their Pulse and is not an old one replayed.

## Decision

- **A rule is a metric, a comparison, a threshold and a window.** Metrics:
  error rate (%), cost (US$), p95 latency (ms) and calls, all over the last
  1 to 1,440 minutes of a project's rollups. "Error rate above 3 % for ten
  minutes" is the error rate over a ten-minute window; "more than $5 an hour"
  is cost over sixty. Error rate and p95 latency need at least ten calls in
  the window, so one failed call at night is not a 100 % error rate. A project
  holds at most 20 rules, and only its owners change them; each change goes
  into the audit chain.
- **Workers evaluate every rule every 30 seconds, one worker per rule.** Each
  round locks the enabled rules with `FOR UPDATE SKIP LOCKED`, so several
  workers share the work and never evaluate a rule twice. A rule that starts
  breaching opens an alert event (fired at, value); one that stops breaching,
  or runs out of data, resolves it. Both transitions queue a webhook. So does
  an owner turning off, or changing the condition of, a firing rule: its event
  is closed and an `alert.resolved` without a value is queued, so a receiver
  is not left with an incident that never ends. Removing a rule removes its
  history and sends nothing more.
- **Webhooks go through an outbox.** The event and its delivery row are written
  in the same transaction as the rule's new state, so a crash cannot lose a
  delivery or send one for a state that was never saved. A delivery loop picks
  due rows with `SKIP LOCKED`, sends them, and on failure retries after 30 s,
  2, 10 and 30 minutes and 2 hours before giving up. The body is fixed when
  the row is written, so every attempt sends the same bytes; only the
  signature's timestamp changes. Only workers make outbound requests: the API
  queues "Send test" like any other delivery.
- **Every request is signed.** Each rule has its own secret, 32 random bytes
  shown once when the rule is created or its secret is rotated, and stored
  encrypted with ASP.NET Core Data Protection under the key ring the API
  already keeps in PostgreSQL. A request carries
  `Pulse-Signature: t=<unix seconds>,v1=<hex HMAC-SHA256(secret, "<t>.<body>")>`,
  the delivery's id in `Pulse-Delivery` and the event in `Pulse-Event`.
  Receivers recompute the HMAC over the raw body, compare in constant time and
  refuse timestamps more than five minutes old; the delivery id lets them drop
  a retry they already handled.
- **Outbound requests are fenced in.**
  - The URL must be absolute `https://`, with no user name or password, and is
    checked when the rule is saved and again before every attempt.
  - The host's addresses are resolved by Pulse and every one of them must be
    public: loopback, private (RFC 1918), shared (100.64/10), link-local
    (including the metadata services), multicast, documentation, benchmark and
    reserved ranges are refused, in IPv4 and IPv6, and IPv4 addresses mapped or
    translated into IPv6 are checked as IPv4. One refused address refuses the
    host, so a name cannot mix a public address with an internal one.
  - The connection is opened to the address that was checked, so a second DNS
    answer cannot swap it (DNS rebinding); TLS still verifies the certificate
    against the host name.
  - No proxies, no redirects (a 3xx is a failure), a 5 s connect timeout, a
    10 s overall timeout, a 16 KiB request body, and the response body is never
    read or stored: Pulse keeps only the status code, so a delivery cannot be
    used to read a page from someone else's network either.
  - A self-hosted Pulse whose receivers live on its own network can list
    those networks in `Pulse:Alerts:AllowedNetworks` (CIDR, empty by default).
    An address inside a listed network is allowed whatever range it is in;
    every other address is still checked as above, so listing `10.20.0.0/16`
    does not open loopback or the metadata service.
- **The dashboard shows rules, their state and their deliveries.** The Alerts
  page lists each rule with its last value against its threshold, the events
  of the last 30 days, and each rule's latest deliveries with their status, so
  a team can see that a webhook failed without reading worker logs.

## Consequences

- An alert fires within about a minute of the rollups crossing the threshold:
  up to 30 s for the evaluation and the time the spans take to be stored.
- A rule flaps if its value hovers at the threshold; each flap is an event and
  two deliveries. Hysteresis can come later, measured on real rules.
- Data Protection keys must be kept as long as rules use secrets they
  protected. A secret that can no longer be read fails its deliveries with a
  clear reason; rotating the secret fixes it.
- Receivers on private networks need an explicit allow-list entry. That is a
  deliberate step, documented with the setting.

## Alternatives considered

- **Email.** Needs an SMTP account or a provider, so a self-hosted Pulse would
  not work out of the box; a webhook reaches Slack, PagerDuty or a mail relay
  through the receiver the team already runs.
- **Evaluating in the API.** Every API instance would evaluate every rule, and
  outbound requests would leave the process that also holds sessions. The
  workers already run scheduled rounds and own the database writes.
- **Checking the URL only when it is saved.** DNS answers change; the check has
  to happen at connection time, on the address actually used.
- **One secret per project.** Simpler for teams with many rules, but rotating
  it would break every receiver at once, and one leaked receiver would expose
  all of them.
