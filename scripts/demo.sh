#!/bin/sh
# Starts a SEPARATE demo instance (own data folder data-demo/, port 5200) and fills every menu with demo data using the real local model.
# Your own data in data/ and any server on port 5199 are not touched.
#   scripts/demo.sh            start, seed in the background, open the dashboard
#   scripts/demo.sh --stop     stop the demo instance
set -eu
cd "$(dirname "$0")/.."
ROOT=$(pwd); DATA="$ROOT/data-demo"; PORT=5200
if [ "${1:-}" = "--stop" ]; then scripts/stop.sh --data "$DATA"; exit 0; fi
export PATH="/opt/homebrew/bin:$PATH"
command -v docker >/dev/null && IMG=$(docker image inspect python:3.13-alpine --format '{{.Id}}' 2>/dev/null || true) || IMG=""
[ -n "$IMG" ] && export Autonomix__RunProfiles__0__ImageId="$IMG"
export Autonomix__Engine__ApprovalTimeoutSeconds=3600     # demo only: a pending approval stays visible for an hour
scripts/run.sh --data "$DATA" --port $PORT "$@"
mkdir -p "$DATA"
if [ ! -f "$DATA/seeded" ]; then
  echo "== seeding demo data in the background (about 10 minutes, log: $DATA/seed.log)"
  nohup python3 -I scripts/seed_demo.py "http://127.0.0.1:$PORT" "$DATA" "$DATA/repos" >"$DATA/seed.log" 2>&1 &
fi
echo "   Watch progress: tail -f $DATA/seed.log"
