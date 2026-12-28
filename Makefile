# Shortcuts for running Pulse on your machine. Everything runs in Docker
# (compose.yaml); see the quick start in README.md.

# FAKE_GITHUB=1 adds a fake GitHub to sign in to, so the dashboard works without
# a GitHub OAuth App (deploy/docker-compose.fake-github.yml). Anyone who can
# reach it can sign in as anyone, so use it only on your own machine.
# Compose resolves relative paths from the first file's folder, so the
# override's ../web path needs deploy/docker-compose.yml first, not compose.yaml.
COMPOSE ?= docker compose $(if $(FAKE_GITHUB),-f deploy/docker-compose.yml -f deploy/docker-compose.fake-github.yml)
# Options for the simulator, for example SIMULATOR_ARGS="--hours 6 --no-live".
SIMULATOR_ARGS ?=

# The simulator container reads the key from the environment (deploy/docker-compose.yml).
export PULSE_API_KEY

.DEFAULT_GOAL := help
.PHONY: help start up down demo load

help: ## List the targets
	@grep -E '^[a-z]+:.*## ' $(MAKEFILE_LIST) | awk 'BEGIN { FS = ":.*## " } { printf "  make %-6s %s\n", $$1, $$2 }'

start: ## Download the newest release and start it (dashboard at http://localhost:3000, API at :8080)
	$(COMPOSE) up --pull always --no-build --detach --wait --wait-timeout 300

up: ## Build Pulse from this source and start it
	$(COMPOSE) up --build --detach --wait --wait-timeout 300

down: ## Stop Pulse; the data stays in its Docker volumes
	$(COMPOSE) down --remove-orphans

# demo starts Pulse only when it is not running, so a stack started with
# FAKE_GITHUB=1 (or your own compose files) is left as it is. Without --build
# it uses the images that are here, and downloads the release when none are.
demo: ## Send a simulated support assistant's traffic to your Pulse (needs PULSE_API_KEY)
	@if [ -z "$$PULSE_API_KEY" ]; then \
	  echo "make demo sends traffic to one of your projects, so it needs that project's API key:"; \
	  echo "  1. make start FAKE_GITHUB=1 (or set up GitHub sign-in in .env), then sign in at http://localhost:3000"; \
	  echo "  2. open the project's Settings and create a key"; \
	  echo "  3. PULSE_API_KEY=pk_... make demo"; \
	  exit 2; \
	fi
	@$(COMPOSE) ps --services --status running | grep -qx api || $(COMPOSE) up --detach --wait --wait-timeout 300
	$(COMPOSE) --profile demo run --rm --no-deps simulator $(SIMULATOR_ARGS)

# load runs in its own compose project with no host ports, so the stack from
# `make start` keeps running untouched (docs/LOAD-TEST.md).
load: ## Load-test ingest in a separate stack (RATE, DURATION, SPANS: see docs/LOAD-TEST.md)
	sh tests/load/run.sh
