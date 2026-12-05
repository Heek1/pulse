# Shortcuts for running Pulse on your machine. Everything runs in Docker
# (compose.yaml); see the quick start in README.md.

COMPOSE ?= docker compose
# Options for the simulator, for example SIMULATOR_ARGS="--hours 6 --no-live".
SIMULATOR_ARGS ?=

# The simulator container reads the key from the environment (deploy/docker-compose.yml).
export PULSE_API_KEY

.DEFAULT_GOAL := help
.PHONY: help up down demo

help: ## List the targets
	@grep -E '^[a-z]+:.*## ' $(MAKEFILE_LIST) | awk 'BEGIN { FS = ":.*## " } { printf "  make %-6s %s\n", $$1, $$2 }'

up: ## Build and start Pulse (dashboard at http://localhost:3000, API at :8080)
	$(COMPOSE) up --build --detach --wait --wait-timeout 300

down: ## Stop Pulse; the data stays in its Docker volumes
	$(COMPOSE) down

demo: ## Start Pulse and send it a simulated support assistant's traffic (needs PULSE_API_KEY)
	@if [ -z "$$PULSE_API_KEY" ]; then \
	  echo "make demo sends traffic to one of your projects, so it needs that project's API key:"; \
	  echo "  1. make up, then sign in at http://localhost:3000"; \
	  echo "  2. open your project's Settings and create a key"; \
	  echo "  3. PULSE_API_KEY=pk_... make demo"; \
	  exit 2; \
	fi
	$(COMPOSE) up --build --detach --wait --wait-timeout 300
	$(COMPOSE) --profile demo run --rm simulator $(SIMULATOR_ARGS)
