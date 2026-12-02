#!/bin/sh
# Starts Autonomix and opens the web dashboard. This is the first step of every session.
#
#   scripts/run.sh [--demo] [--no-open] [--data DIR] [--port N]
#
#   --demo      also create the disposable demo repository (data/repos/calc-demo) if it does not exist
#   --no-open   do not open a browser (the URL is printed)
#   --data DIR  data folder (default: ./data, ignored by git)
#
# The Owner token is never put in a URL or in the page. On macOS it is copied to the clipboard so you can paste it
# into the sign-in box; elsewhere its file path is printed. It is the file <data>/owner-token (mode 600).
set -eu
cd "$(dirname "$0")/.."
ROOT=$(pwd)
DATA="$ROOT/data"; PORT=5199; OPEN=1; DEMO=0
while [ $# -gt 0 ]; do
  case "$1" in
    --demo) DEMO=1 ;; --no-open) OPEN=0 ;;
    --data) DATA=$(cd "$2" 2>/dev/null && pwd || echo "$2"); shift ;;
    --port) PORT="$2"; shift ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac; shift
done
export PATH="/opt/homebrew/bin:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
URL="http://127.0.0.1:$PORT"

say() { printf '%s\n' "$*"; }
need() { command -v "$1" >/dev/null 2>&1 || { say "missing: $1 ($2)" >&2; exit 1; }; }

say "== Autonomix: checking this machine"
need dotnet "install the .NET 10 SDK"
if curl -s -m 3 http://127.0.0.1:11434/api/version >/dev/null; then say "   ollama: reachable"; else say "   ollama: NOT reachable on 127.0.0.1:11434 (the dashboard will show it; start Ollama to run agents)"; fi
if docker version >/dev/null 2>&1; then say "   docker: available"; else say "   docker: NOT available (needed for test runs; start Docker Desktop)"; fi

if curl -s -m 2 "$URL/api/health" >/dev/null; then
  say "== already running at $URL"
else
  if [ ! -f src/Autonomix.Api/wwwroot/index.html ]; then
    need npm "install Node.js"
    say "== building the web UI (first run)"
    (cd web && { [ -d node_modules ] || npm install --no-audit --no-fund --loglevel=error; } && npm run build >/dev/null)
  fi
  say "== building the API"
  dotnet build src/Autonomix.Api -nologo -v q -m:1 -nodeReuse:false >/dev/null
  mkdir -p "$DATA/repos"
  if [ "$DEMO" = 1 ] && [ ! -e "$DATA/repos/calc-demo" ]; then
    say "== creating the disposable demo repository"; scripts/make-disposable-repo.sh "$DATA/repos" calc-demo >/dev/null
  fi
  say "== starting (log: $DATA/api.log)"
  Autonomix__DataDir="$DATA" nohup dotnet run --project src/Autonomix.Api --no-build --urls "$URL" >"$DATA/api.log" 2>&1 &
  echo $! > "$DATA/api.pid"
  i=0; until curl -s -m 2 "$URL/api/health" >/dev/null; do
    i=$((i+1)); [ $i -gt 40 ] && { say "did not start; see $DATA/api.log" >&2; tail -20 "$DATA/api.log" >&2; exit 1; }
    kill -0 "$(cat "$DATA/api.pid")" 2>/dev/null || { say "stopped early; see $DATA/api.log" >&2; tail -20 "$DATA/api.log" >&2; exit 1; }
    sleep 1
  done
fi

TOKEN_FILE="$DATA/owner-token"
say ""
say "   Dashboard : $URL"
say "   Token file: $TOKEN_FILE"
if command -v pbcopy >/dev/null 2>&1 && [ -f "$TOKEN_FILE" ]; then tr -d '\n' < "$TOKEN_FILE" | pbcopy; say "   The Owner token is on your clipboard: paste it into the sign-in box."; fi
[ "$OPEN" = 1 ] && { command -v open >/dev/null 2>&1 && open "$URL" || { command -v xdg-open >/dev/null 2>&1 && xdg-open "$URL" || true; }; }
say "   Stop with: scripts/stop.sh${DATA:+ --data \"$DATA\"}"
