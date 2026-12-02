#!/bin/sh
# Stops the Autonomix API started by run.sh. Usage: scripts/stop.sh [--data DIR]
set -eu
cd "$(dirname "$0")/.."
DATA="$(pwd)/data"; [ "${1:-}" = "--data" ] && DATA="$2"
PID_FILE="$DATA/api.pid"
[ -f "$PID_FILE" ] || { echo "not started by run.sh (no $PID_FILE)"; exit 0; }
PID=$(cat "$PID_FILE")
# only stop it if the pid still belongs to this API
if ps -p "$PID" -o command= 2>/dev/null | grep -q "Autonomix.Api"; then kill "$PID"; echo "stopped $PID"; else echo "process $PID is not Autonomix; left alone"; fi
rm -f "$PID_FILE"
