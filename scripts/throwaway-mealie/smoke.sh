#!/usr/bin/env bash
# Run the MCP smoke test from Git Bash on Windows against a throwaway Mealie in WSL (see docs/UPGRADING.md).
# Usage: smoke.sh <port> <path-to-MealieMcp.exe> <output-file> [smoke args, e.g. --full]
# The API token is read from the token file setup-mealie.sh wrote in WSL and is never printed.
# MEALIE_SMOKE_HOME (default /root/mealie-smoke) is where that token file lives, inside WSL.
set -uo pipefail
PORT="$1"; EXE="$2"; OUT="$3"; shift 3
SMOKE_HOME="${MEALIE_SMOKE_HOME:-/root/mealie-smoke}"
REPO="$(cd "$(dirname "$0")/../.." && pwd)"
export MEALIE_BASE_URL="http://localhost:$PORT"
MEALIE_API_TOKEN="$(wsl.exe -d Ubuntu --exec bash -c "cat $SMOKE_HOME/token-$PORT" | tr -d '\r\n')"
export MEALIE_API_TOKEN
cd "$REPO" || exit 1
dotnet run --project tests/MealieMcp.Smoke -c Release -- "$EXE" "$@" > "$OUT" 2>&1
code=$?
grep -E "FAIL|FULL SMOKE|SMOKE OK|SMOKE FAILED|Unhandled|Exception" "$OUT" | head -n 60
echo "exit=$code"
exit $code
