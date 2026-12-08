# 0038. Client addresses behind a reverse proxy

- **Status:** accepted
- **Date:** 2026-12-08

## Context

Ingest keeps three of its limits per client address: authentication failures
(decision 0010), requests to `POST /v1/spans` and `POST /v1/traces`, and polls
of `GET /v1/guard` (decision 0026). The address is the connection's.

In production the API usually sits behind a TLS-terminating proxy or a load
balancer. Then every connection comes from the proxy, every client shares one
budget, and one noisy or hostile client can lock out all the others. The
threat model lists this as a residual risk.

The usual fix is to read `X-Forwarded-For`. Read from anyone, it lets every
client choose the address its limits count against, so a brute-force attempt
could send each guess from a new "address".

## Decision

- A new setting, `Pulse:ForwardedHeaders:TrustedProxies`, lists the proxies in
  front of the API: IP addresses and CIDR networks separated by commas or
  spaces, such as `10.0.0.0/8, 192.0.2.10`. In Compose it is
  `PULSE_TRUSTED_PROXIES`.
- With nothing listed, which is the default, forwarded headers are ignored, as
  before. The defaults of ASP.NET Core's middleware, which trust loopback, are
  cleared, so only what the operator lists is trusted.
- With a list, the API reads `X-Forwarded-For` and `X-Forwarded-Proto` with
  ASP.NET Core's forwarded-headers middleware, first in the pipeline. It walks
  the addresses from the right and stops at the first one that is not a listed
  proxy: that address is the client. Whatever a client wrote further left is
  never reached. `X-Forwarded-Host` is not read; the public origin comes from
  `Pulse:Auth:PublicUrl` (decision 0015).
- An entry that is neither an address nor a network stops the API at start-up
  with a message naming the setting.
- Only proxies that append the connecting address to `X-Forwarded-For` belong
  in the list: nginx with `$proxy_add_x_forwarded_for`, Caddy, Traefik, and
  cloud load balancers do. The dashboard's own server does not. It passes the
  API whatever `X-Forwarded-For` the browser sent, so it must not be listed.
  Requests through it keep counting against its address.

## Consequences

- Behind a listed proxy, each client has its own budgets, and a client cannot
  spread guesses over made-up addresses.
- A wrong list fails in one of two safe ways. A proxy left out means its
  clients share a budget, as before. A list that does not parse stops the API
  from starting. Listing a host that does not append the address would let
  clients choose theirs, which the documentation warns against.
- `TrustedProxyTests` covers a listed proxy, an address or network that does
  not match, a client that prepends addresses, and a list that does not parse.
