# Traffic simulator

Sends the traffic of the [live demo](https://heek1.github.io/pulse/) to your own
Pulse: a support assistant answering tickets in six flows. It uses six models
from three providers and has a daily rhythm. It also produces retries, timeouts,
failing tools, two provider incidents a day, masked personal data, spend close
to a budget, and customers who rate some of the answers. It is the same deterministic simulator the demo runs in the
browser ([`web/lib/demo/simulator.ts`](../../web/lib/demo/simulator.ts),
[decision 0021](../../docs/decisions/0021-static-demo.md)).

## With make

From the repository root, with Docker:

1. Run `make start`, then sign in at <http://localhost:3000>. Without a GitHub
   OAuth App in `.env`, run `make start FAKE_GITHUB=1` to sign in with a fake
   GitHub that only your machine can reach.
2. Open the project's **Settings**, create an API key and copy it.
3. Send traffic to that project:

   ```bash
   PULSE_API_KEY=pk_... make demo
   ```

`make demo` starts Pulse if it is not running (a running Pulse is left as it
is). It sends the requests that finished in the last 24 hours, then keeps
sending new ones as they finish, until you press Ctrl+C. Pass options with
`SIMULATOR_ARGS`, for example `SIMULATOR_ARGS="--hours 6 --no-live"`.

Without `make` (on Windows, for example), run the same container yourself:

```bash
docker compose up --pull always --no-build --detach --wait
PULSE_API_KEY=pk_... docker compose --profile demo run --rm --no-deps simulator
```

## With Node.js

Node.js 22.18 or later runs the TypeScript file directly:

```bash
PULSE_API_KEY=pk_... node examples/simulator/main.ts --url http://localhost:8080
```

| Option | Default | Meaning |
|---|---|---|
| `--hours N` | 24 | Send the requests that finished in the last N hours first (0 to 144) |
| `--no-live` | live | Stop after that, instead of sending new requests as they finish |
| `--url URL` | `PULSE_API_URL`, else `http://localhost:8080` | The Pulse API |

## Notes

- Pulse stores each span once and one rating per request, so running the
  simulator again, or with more hours, adds only what it has not sent before.
- Ratings go to [`POST /v1/feedback`](../../docs/api/ingest.md#user-feedback),
  one request each. Pulse stamps them when they arrive, so those of past hours
  show the time of the run; charts count them by when their request started.
- Batches stay within the [ingest limits](../../docs/api/ingest.md) (500 spans,
  1 MiB). When Pulse answers `429` or `503`, the simulator waits as long as
  `Retry-After` says and tries again. Any other refusal stops it, with the
  reason.
- The key is read from `PULSE_API_KEY` and is never printed.
- The personal data in the traffic is already masked, the way the Python SDK's
  Privacy Shield would mask it (`<email:…>`, `pulse.privacy.email`). The
  simulator sends no real personal data.
- The assistant runs as if Budget Guard gave it $140 a day with the `downgrade`
  policy: once a busy weekday has spent that, until midnight UTC its
  `claude-sonnet-5-5` and `gpt-4.1` calls go to `claude-haiku-5-5` and
  `gpt-5-mini`, with the `pulse.guard.*` attributes the Python SDK would set.
  Set the same budget on the project's **Budget** page to watch it there too.
