#!/usr/bin/env bash
# Run a Playwright check against THIS checkout's Studio, signed in, with /api going to the test server (#2168).
# Usage: scripts/agent-studio-check.sh [check-file-name]   (default: source-tab.check.ts, in src/automaton-studio-vue/smoke/checks)
# Run on the test server as the agent user. Addresses and logins come from accounts.env
# (AUTOMATON_TEST_ACCOUNTS or ~/.config/automaton-test/accounts.env); nothing is printed from it but the API host.
# Studio listens on loopback only. Viewing checks change nothing; checks that save or deploy must use throwaway e2e- apps and remove them.
set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
env_file="${AUTOMATON_TEST_ACCOUNTS:-$HOME/.config/automaton-test/accounts.env}"
out="${AUTOMATON_SMOKE_DIR:-$repo/src/automaton-studio-vue/smoke-results}"
port="${AUTOMATON_STUDIO_CHECK_PORT:-5199}"

get() { grep -m1 "^$1=" "$env_file" | cut -d= -f2- | tr -d '\r'; }

# The only API this script may talk to is the test server's own, from accounts.env.
require_test_api() {
  local wanted="$1" configured="$2"
  if [[ -z "$configured" ]]; then echo "refused: AUTOMATON_TEST_API_URL is not set in accounts.env" >&2; return 1; fi
  if [[ "${wanted%/}" != "${configured%/}" ]]; then
    echo "refused: API host '$(host_of "$wanted")' is not the test server's API host '$(host_of "$configured")'" >&2; return 1
  fi
}
host_of() { local h="${1#*://}"; echo "${h%%/*}"; }

if [[ "${1:-}" == --check-api ]]; then   # used by scripts/tests/agent-studio-check-test.sh
  require_test_api "${2:-}" "${3:-}"; exit $?
fi

[[ -f "$env_file" ]] || { echo "accounts.env not found (set AUTOMATON_TEST_ACCOUNTS)" >&2; exit 1; }
configured_api="$(get AUTOMATON_TEST_API_URL)"
api="${AUTOMATON_STUDIO_CHECK_API:-$configured_api}"
require_test_api "$api" "$configured_api"
check="${1:-source-tab.check.ts}"
[[ "$check" =~ ^[A-Za-z0-9._-]+\.check\.ts$ ]] || { echo "check must be a *.check.ts file name in smoke/checks" >&2; exit 1; }
[[ -f "$repo/src/automaton-studio-vue/smoke/checks/$check" ]] || { echo "no such check: $check" >&2; exit 1; }

# One browser at a time on this machine: in $HOME, because every agent run has its own TMPDIR.
wait_s="${AUTOMATON_STUDIO_CHECK_WAIT:-600}"
exec 9>"$HOME/.agent-studio-check.lock"
if ! flock -n 9; then
  echo "another Studio check is running; waiting up to ${wait_s}s" >&2
  flock -w "$wait_s" 9 || { echo "another Studio check is still running" >&2; exit 1; }
fi
if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then echo "port $port is already in use; set AUTOMATON_STUDIO_CHECK_PORT" >&2; exit 1; fi

cd "$repo/src/automaton-studio-vue"
[[ -d node_modules ]] || npm ci --no-audit --no-fund >/dev/null
mkdir -p "$out"
log="$(mktemp)"
VITE_API_BASE_URL="" AUTOMATON_STUDIO_PROXY_TARGET="${api%/}" node_modules/.bin/vite --host 127.0.0.1 --port "$port" --strictPort >"$log" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; rm -f "$log"' EXIT
for _ in $(seq 1 60); do
  kill -0 "$pid" 2>/dev/null || { echo "Studio did not start:" >&2; tail -n 20 "$log" >&2; exit 1; }
  curl -fs -o /dev/null "http://127.0.0.1:$port/" && break
  sleep 1
done
echo "Studio from $(git -C "$repo" rev-parse --short HEAD) on 127.0.0.1:$port, API $(host_of "$api")"

browser="${PLAYWRIGHT_CHROMIUM_EXECUTABLE:-$(ls -d "$HOME"/.agent-browser/browsers/chrome-*/chrome 2>/dev/null | tail -1 || true)}"
PLAYWRIGHT_CHROMIUM_EXECUTABLE="$browser" AUTOMATON_TEST_STUDIO_URL="http://127.0.0.1:$port" AUTOMATON_SMOKE_DIR="$out" \
  npx playwright test --config smoke/branch-check.config.ts "$check"
echo "screenshots in $out"
