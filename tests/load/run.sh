#!/bin/sh
# Runs the ingest load test (docs/LOAD-TEST.md, docs/decisions/0036):
#
#   sh tests/load/run.sh                       (or `make load`)
#   RATE=400 DURATION=2m sh tests/load/run.sh  (settings: see tests/load/ingest.js)
#   WORKERS=2 sh tests/load/run.sh             (run two workers on the stream)
#   KEEP=1 sh tests/load/run.sh                (leave the stack running afterwards)
#
# It starts Pulse as its own compose project, "pulse-load", with no host ports,
# so a Pulse you already run is left alone. It creates an ingest key, has k6
# send batches at a fixed rate, then waits until PostgreSQL holds every span
# the API accepted, and reports how long the workers needed to catch up.
# Unless KEEP=1, the stack and its volumes are removed at the end.
set -eu

cd "$(dirname "$0")/../.."

# Git Bash on Windows would rewrite /app/pulse into a Windows path.
export MSYS_NO_PATHCONV=1

compose() {
  docker compose --project-name pulse-load \
    --file deploy/docker-compose.yml --file deploy/docker-compose.load.yml "$@"
}

psql_value() {
  compose exec -T postgres psql --username=pulse --dbname=pulse --tuples-only --no-align --command="$1" | tr -d '\r'
}

cleanup() {
  if [ -n "${sampler:-}" ]; then
    kill "$sampler" 2>/dev/null || true
  fi
  if [ "${KEEP:-0}" != 1 ]; then
    compose --profile load down --volumes --remove-orphans >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT INT TERM

results=tests/load/results
mkdir -p "$results"
rm -f "$results/summary.json" "$results/accepted.txt" "$results/stats.txt"
# k6 runs as its own user; let it write the summary on Linux hosts too.
chmod 0777 "$results"

echo "Building and starting the load stack (pulse-load)..."
compose up --build --detach --wait --wait-timeout 300 --scale "worker=${WORKERS:-1}" api worker

PULSE_API_KEY=$(compose exec -T worker /app/pulse create-key --project load --name load-test | tr -d '\r')
case "$PULSE_API_KEY" in
  "" | *" "*)
    echo "Could not create an ingest key in the load stack." >&2
    exit 1
    ;;
esac
export PULSE_API_KEY

# CPU and memory of each container every five seconds, for the report.
(
  ids=$(compose ps --quiet api worker postgres redis | tr '\n' ' ')
  while sleep 5; do
    # shellcheck disable=SC2086 # one argument per container id
    docker stats --no-stream --format '{{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}' $ids
  done
) >"$results/stats.txt" 2>/dev/null &
sampler=$!

started=$(date +%s)
k6_status=0
compose --profile load run --rm --no-deps k6 || k6_status=$?
finished=$(date +%s)
kill "$sampler" 2>/dev/null || true
sampler=

accepted=$(tr -d '\r\n' <"$results/accepted.txt" 2>/dev/null || echo 0)
count="SELECT count(*) FROM spans s JOIN projects p ON p.id = s.project_id WHERE p.slug = 'load'"
waited=0
stored=$(psql_value "$count")
while [ "$stored" -lt "$accepted" ] && [ "$waited" -lt 600 ]; do
  sleep 1
  waited=$((waited + 1))
  stored=$(psql_value "$count")
done

echo "Stored $stored of $accepted accepted spans; the workers caught up ${waited}s after k6 finished ($((finished - started))s run)."
echo "Busiest moments (CPU, memory) per container: $results/stats.txt"
sort -t "$(printf '\t')" -k2 -rn "$results/stats.txt" 2>/dev/null | awk -F '\t' '!seen[$1]++ { print "  " $1 "\t" $2 "\t" $3 }' || true

if [ "$stored" -lt "$accepted" ]; then
  echo "Not every accepted span was stored within 10 minutes." >&2
  exit 1
fi
if [ "$k6_status" -ne 0 ]; then
  echo "k6 exited with $k6_status: a threshold in tests/load/ingest.js was crossed (see above)." >&2
  exit "$k6_status"
fi
