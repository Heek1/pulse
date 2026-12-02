# Contributing to Pulse

Thanks for your interest. Pulse aims to be small, fast and well tested; these
notes keep it that way.

## Prerequisites

| Tool | Version | Used for |
|---|---|---|
| .NET SDK | 10.0.4xx (see `global.json`) | API, workers, tests |
| Docker | 24+ with Compose v2 | Postgres, Redis, integration tests (Testcontainers) |
| Node.js | 22 LTS | Dashboard and TypeScript SDK |
| Python | 3.11+ | Python SDK |

## Getting started

```bash
git clone https://github.com/Heek1/pulse.git
cd pulse
docker compose up -d --build      # Postgres, Redis, API, worker
curl http://localhost:8080/readyz # {"status":"Healthy",...}
curl http://localhost:8081/readyz # the worker
```

If a port is already taken on your machine, copy `.env.example` to `.env` and
change `PULSE_API_PORT` (or the other ports) there.

To send a first span, create an API key for a local project (printed once, on
standard output) and post a batch as described in [`docs/api/ingest.md`](docs/api/ingest.md):

```bash
export PULSE_API_KEY=$(docker compose exec -T worker /app/pulse create-key --project demo)
```

To run a service from your IDE instead, start only the stores with
`docker compose up -d postgres redis` and run `dotnet run --project src/Pulse.Api`
(it listens on `http://localhost:5080`; the worker on `5081`).

Run the .NET tests (Docker must be running for the integration tests):

```bash
dotnet test
```

## Workflow

1. Branch from `main`: `feat/…`, `fix/…`, `docs/…`, `chore/…`, `ci/…`.
2. Write the test first where it is practical, then the change. Keep one pull
   request focused on one thing.
3. Before pushing, run locally:
   ```bash
   dotnet format --verify-no-changes
   dotnet build -warnaserror
   dotnet test
   ```
4. Open a pull request and fill in the template. CI must be green before merge;
   pull requests are squash-merged.

## Commit messages

[Conventional Commits](https://www.conventionalcommits.org/), in English:

```
feat(api): accept gzip-compressed span batches
fix(sdk): keep the parent span across asyncio tasks
docs: explain the retention model
```

Explain *why* in the body when it is not obvious from the diff.

## Quality bar

- Nullable reference types on; analyzers on; warnings are errors.
- Test coverage of core logic ≥ 80 %. Tests assert behaviour, not
  implementation details.
- No `TODO` without a link to an issue.
- Integration tests use real Postgres and Redis through Testcontainers, never
  in-memory fakes of them.
- Every important design decision gets a short record in `docs/decisions/`.

## Security

Never commit secrets, tokens or real personal data; example configuration uses
obvious placeholders. Report vulnerabilities privately — see
[`SECURITY.md`](SECURITY.md).

## Licence

By contributing you agree that your contributions are licensed under the
[MIT licence](LICENSE).
