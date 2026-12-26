#!/usr/bin/env bash
set -euo pipefail

CLEAN_VOLUMES=false

for arg in "$@"; do
  case "$arg" in
    --clean-volumes|-v) CLEAN_VOLUMES=true ;;
    -h|--help)
      echo "Usage: ./scripts/stop-debug.sh [--clean-volumes|-v]"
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
PID_FILE="$REPO_ROOT/.debug-pids"
COMPOSE_FILE="$REPO_ROOT/deploy/docker-compose.yml"

# 1. Stop recorded debug PIDs and their child processes
if [[ -f "$PID_FILE" ]]; then
  echo "Stopping local debug processes..."
  while IFS= read -r pid; do
    if [[ -n "$pid" ]] && kill -0 "$pid" 2>/dev/null; then
      pkill -TERM -P "$pid" 2>/dev/null || true
      kill -TERM "$pid" 2>/dev/null || true
    fi
  done < "$PID_FILE"
  rm -f "$PID_FILE"
fi

# 2. Fallback sweep for lingering Manager, Agent, and Vite processes in this repo
pkill -TERM -f "Scheduler\.Manager" 2>/dev/null || true
pkill -TERM -f "Scheduler\.Agent" 2>/dev/null || true
pkill -TERM -f "$REPO_ROOT/ui/node_modules/.bin/vite" 2>/dev/null || true

# 3. Stop Docker Compose infrastructure
if [[ "$CLEAN_VOLUMES" == "true" ]]; then
  echo "Stopping containers and removing persistent volumes..."
  docker compose -f "$COMPOSE_FILE" down -v
else
  echo "Stopping containers (preserving persistent volumes)..."
  docker compose -f "$COMPOSE_FILE" down
fi

echo "Done."
