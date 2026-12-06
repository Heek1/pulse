# 0027. Live updates: trace announcements over SignalR

- **Status:** accepted
- **Date:** 2026-12-06

## Context

The traces list, and the Heartbeat drawn from it (decision 0020), learn about
new requests by reading the newest page every five seconds. Every open
dashboard therefore queries PostgreSQL twelve times a minute whether anything
happened or not, and a request still shows up as much as five seconds after
it was stored. The architecture (section 6) calls for a SignalR hub that
pushes "span finished" events instead.

The events must not become a second, weaker read path. The list has filters
(time, status, model, name, user, session, tag, duration, cost) that only the
query API applies, and every read checks that the user may see the project. A
member removed from an organisation must stop learning about its traffic, and
another site must not be able to open the stream with a visitor's cookie.

## Decision

- **Workers announce what they stored, nothing more.** After a batch commits,
  the worker publishes one message per project on a Redis Pub/Sub channel
  (`<prefix>live`): the traces the batch inserted spans into, newest first, at
  most 100, each with its id, start, end and how many new spans and errors it
  got, plus a count of any left out. It is built from the rows the insert
  returned, so a batch delivered twice announces nothing the second time. No
  names, models, content or cost leave the database this way. Publishing is
  fire-and-forget: a lost message only delays the dashboard until its next
  read.
- **A hub at `/hubs/live` for signed-in dashboard users.** It uses the session
  cookie like every dashboard route. A client calls `Watch(projectId)`; the
  hub checks membership the way the query API does and answers "Project not
  found" for both a missing and a forbidden project. A connection watches at
  most four projects, a user keeps at most eight connections, and clients may
  send at most 1 KiB per message: they only ever call `Watch` and `Unwatch`.
- **Only the dashboard's own pages can connect.** A WebSocket handshake carries
  no CSRF token, so the hub refuses any request whose `Origin` is not the
  dashboard's public URL (or, without one, the host the request was sent to)
  and any request a browser marks as cross-site in `Sec-Fetch-Site`. The
  `SameSite=Lax` session cookie already stays home on cross-site handshakes;
  this is the second lock.
- **Connections re-authenticate every ten minutes.** The hub closes each
  connection ten minutes after it opened; the client reconnects at once with
  the cookie and watches again, which checks the session and membership anew.
  Signing out or losing access therefore ends the stream within ten minutes,
  and even then it only ever said that something happened: the traces
  themselves are read through the query API, which checks access every time.
- **Every API instance forwards every message to its own clients, at most four
  times a second per project.** Each instance subscribes to the channel, skips
  projects none of its connections watches, merges what arrives for a project
  (one entry per trace, the newest 100) and sends it to the project's group
  every 250 ms. A burst of thousands of spans a second becomes four small
  messages a second per browser. No SignalR backplane is needed, because the
  messages come from Redis to every instance anyway.
- **The dashboard reads the list again when told.** An announcement makes the
  list read its newest page within a second, with its filters, so what appears
  is exactly what the list would show and the Heartbeat keeps pointing at
  traces the list can open. While connected, the five-second poll becomes a
  thirty-second safety net; while reconnecting or blocked, the five-second
  poll carries on. WebSockets go through the dashboard's proxy like the API,
  and SignalR falls back to Server-Sent Events or long polling where a proxy
  in between refuses them.

## Consequences

- New requests reach an open dashboard about a second after they are stored,
  and idle dashboards stop querying PostgreSQL every five seconds.
- Each API instance receives every project's announcements. They are small,
  and skipped early for projects nobody watches; when that stops being cheap,
  per-project channels subscribed on the first `Watch` are the next step.
- A removed member can learn for up to ten minutes that a project is busy,
  without seeing a single trace.
- The static demo has no server; it keeps reading its in-browser simulator
  every five seconds.

## Alternatives considered

- **Server-Sent Events from a plain endpoint.** Simpler on the server, but
  SignalR brings reconnects, transport fallback and groups, and the
  architecture already names it.
- **Pushing full trace rows to the browser.** It would skip a read, but the
  hub would have to apply every list filter and every access rule itself, and
  span names and models would travel through Redis to every API instance.
- **Checking membership for every message.** Correct at once, but a database
  query per project per flush on every instance; a ten-minute lifetime bounds
  the same risk for no cost.
