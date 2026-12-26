#!/usr/bin/env bash
set -euo pipefail

INFRA_ONLY=false
NO_UI=false
NO_AGENT=false

for arg in "$@"; do
  case "$arg" in
    --infra-only) INFRA_ONLY=true ;;
    --no-ui) NO_UI=true ;;
    --no-agent) NO_AGENT=true ;;
    -h|--help)
      echo "Usage: ./scripts/start-debug.sh [--infra-only] [--no-ui] [--no-agent]"
      exit 0
      ;;
    *)
      echo "Unknown option: $arg" >&2
      exit 1
      ;;
  esac
done

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

if [[ ! -f .env && -f .env.example ]]; then
  cp .env.example .env
  echo "Created .env from .env.example."
fi

if [[ -f .env ]]; then
  set -a
  # shellcheck disable=SC1091
  source .env
  set +a
fi

POSTGRES_DB="${POSTGRES_DB:-scheduler}"
POSTGRES_USER="${POSTGRES_USER:-scheduler}"
POSTGRES_PASSWORD="${POSTGRES_PASSWORD:-change_me_local_dev}"
SCHEDULER_ADMIN_PASSWORD="${SCHEDULER_ADMIN_PASSWORD:-Admin@12345!}"
NATS_URL="${NATS_URL:-nats://localhost:4222}"
OPENOBSERVE_ENABLED="${OPENOBSERVE_ENABLED:-true}"
OPENOBSERVE_URL="${OPENOBSERVE_URL:-http://localhost:5080}"
OPENOBSERVE_ORG="${OPENOBSERVE_ORG:-default}"
OPENOBSERVE_STREAM="${OPENOBSERVE_STREAM:-scheduler-logs}"
OPENOBSERVE_USER="${OPENOBSERVE_USER:-root@scheduler.local}"
OPENOBSERVE_PASSWORD="${OPENOBSERVE_PASSWORD:-OpenObserve@123!}"
LOG_RETENTION_DAYS="${LOG_RETENTION_DAYS:-7}"
LOG_MAX_SIZE_GB="${LOG_MAX_SIZE_GB:-10}"

COMPOSE_FILE="$REPO_ROOT/deploy/docker-compose.yml"

echo "Starting PostgreSQL 18, NATS, and OpenObserve containers..."
docker compose -f "$COMPOSE_FILE" up -d

echo "Waiting for scheduler-postgres to become healthy..."
HEALTHY=false
for _ in $(seq 1 30); do
  STATUS="$(docker inspect --format '{{.State.Health.Status}}' scheduler-postgres 2>/dev/null || true)"
  if [[ "$STATUS" == "healthy" ]]; then
    HEALTHY=true
    break
  fi
  sleep 2
done

if [[ "$HEALTHY" != "true" ]]; then
  echo "ERROR: PostgreSQL container 'scheduler-postgres' did not become healthy in time." >&2
  exit 1
fi

echo "PostgreSQL 18, NATS, and OpenObserve are running."

print_summary() {
  echo ""
  echo "=== Local Debug Endpoints ==="
  echo "  PostgreSQL 18 : localhost:5432 (db=$POSTGRES_DB, user=$POSTGRES_USER)"
  echo "  NATS Broker   : $NATS_URL"
  echo "  NATS Monitor  : http://localhost:8222"
  echo "  OpenObserve UI: $OPENOBSERVE_URL ($OPENOBSERVE_USER / $OPENOBSERVE_PASSWORD)"
  echo "  Log Retention : ${LOG_RETENTION_DAYS} days / ${LOG_MAX_SIZE_GB} GB max"
  if [[ "$INFRA_ONLY" != "true" ]]; then
    echo "  Manager API   : http://localhost:5000"
    echo "  Swagger UI    : http://localhost:5000/swagger"
    echo "  Health / Ready: http://localhost:5000/health | http://localhost:5000/ready"
    if [[ "$NO_UI" != "true" ]]; then
      echo "  Web UI        : http://localhost:5173"
    fi
    echo "  Default Admin : admin / $SCHEDULER_ADMIN_PASSWORD"
  fi
  echo ""
}

if [[ "$INFRA_ONLY" == "true" ]]; then
  print_summary
  echo "To stop containers: ./scripts/stop-debug.sh"
  exit 0
fi

PIDS=()
PID_FILE="$REPO_ROOT/.debug-pids"
: > "$PID_FILE"

cleanup() {
  echo ""
  echo "Stopping local debug processes..."
  for pid in "${PIDS[@]:-}"; do
    if kill -0 "$pid" 2>/dev/null; then
      pkill -TERM -P "$pid" 2>/dev/null || true
      kill -TERM "$pid" 2>/dev/null || true
    fi
  done
  wait 2>/dev/null || true
  rm -f "$PID_FILE"
  echo "Processes stopped. Docker containers are still running (stop with ./scripts/stop-debug.sh)."
}
trap cleanup INT TERM

CONN_STR="Host=localhost;Port=5432;Database=$POSTGRES_DB;Username=$POSTGRES_USER;Password=$POSTGRES_PASSWORD"

echo "Starting Scheduler.Manager..."
ASPNETCORE_ENVIRONMENT=Development \
ConnectionStrings__SchedulerDb="$CONN_STR" \
Scheduler__AutoMigrateOnStartup=true \
Scheduler__Nats__Url="$NATS_URL" \
OPENOBSERVE_ENABLED="$OPENOBSERVE_ENABLED" \
OPENOBSERVE_URL="$OPENOBSERVE_URL" \
OPENOBSERVE_ORG="$OPENOBSERVE_ORG" \
OPENOBSERVE_STREAM="$OPENOBSERVE_STREAM" \
OPENOBSERVE_USER="$OPENOBSERVE_USER" \
OPENOBSERVE_PASSWORD="$OPENOBSERVE_PASSWORD" \
LOG_RETENTION_DAYS="$LOG_RETENTION_DAYS" \
LOG_MAX_SIZE_GB="$LOG_MAX_SIZE_GB" \
dotnet run --project src/Scheduler.Manager --urls http://localhost:5000 &
PIDS+=($!)
echo "$!" >> "$PID_FILE"

if [[ "$NO_AGENT" != "true" ]]; then
  echo "Starting Scheduler.Agent..."
  DOTNET_ENVIRONMENT=Development \
  Agent__ManagerBaseUrl="http://localhost:5000" \
  Agent__NatsUrl="$NATS_URL" \
  Agent__IsCoLocated=true \
  OPENOBSERVE_ENABLED="$OPENOBSERVE_ENABLED" \
  OPENOBSERVE_URL="$OPENOBSERVE_URL" \
  OPENOBSERVE_ORG="$OPENOBSERVE_ORG" \
  OPENOBSERVE_STREAM="$OPENOBSERVE_STREAM" \
  OPENOBSERVE_USER="$OPENOBSERVE_USER" \
  OPENOBSERVE_PASSWORD="$OPENOBSERVE_PASSWORD" \
  LOG_RETENTION_DAYS="$LOG_RETENTION_DAYS" \
  LOG_MAX_SIZE_GB="$LOG_MAX_SIZE_GB" \
  dotnet run --project src/Scheduler.Agent &
  PIDS+=($!)
  echo "$!" >> "$PID_FILE"
fi

if [[ "$NO_UI" != "true" ]]; then
  echo "Starting React UI (Vite)..."
  (
    cd "$REPO_ROOT/ui"
    if [[ ! -d node_modules ]]; then
      npm install
    fi
    npm run dev
  ) &
  PIDS+=($!)
  echo "$!" >> "$PID_FILE"
fi

print_summary
echo "Press Ctrl+C to stop Manager, Agent, and UI."
wait
