#!/usr/bin/env bash
# Tests scripts/ci/wait-for-turn.sh with a fake gh (#2008).
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
mkdir "$tmp/bin"
cat > "$tmp/bin/gh" <<'G'
#!/usr/bin/env bash
# gh api <path>: runs list returns $RUNS_JSON for in_progress only; jobs returns $tmp/jobs-<id>.json
path=$2
case "$path" in
  *"/workflows/release-install-check.yml/runs?status=in_progress"*) cat "$FAKE/runs.json" ;;
  */workflows/*) echo '{"workflow_runs":[]}' ;;
  */actions/runs/*/jobs*) id=${path#*/actions/runs/}; id=${id%%/*}; cat "$FAKE/jobs-$id.json" ;;
esac
G
chmod +x "$tmp/bin/gh"
export FAKE=$tmp PATH="$tmp/bin:$PATH" GH_REPO=o/r POLL_SECONDS=1 MAX_WAIT_SECONDS=2

run() { RUN_ID=$1 bash "$root/scripts/ci/wait-for-turn.sh" 2>&1; }
fail() { echo "FAIL: $*"; exit 1; }

# A newer run (200) already past its wait step: older run 100 must wait (and time out here).
echo '{"workflow_runs":[{"id":200}]}' > "$tmp/runs.json"
echo '{"jobs":[{"steps":[{"name":"Wait for earlier runs","status":"completed"},{"name":"x","status":"in_progress"}]}]}' > "$tmp/jobs-200.json"
out=$(run 100 || true); grep -q "Waiting for earlier run(s): 200" <<<"$out" || fail "older run did not wait: $out"

# A newer run still waiting does not block the older one.
echo '{"jobs":[{"steps":[{"name":"Wait for earlier runs","status":"in_progress"}]}]}' > "$tmp/jobs-200.json"
out=$(run 100) || fail "older run blocked by waiting newer run: $out"; grep -q "starting" <<<"$out" || fail "$out"

# An earlier active run still blocks; the run itself does not.
echo '{"workflow_runs":[{"id":50},{"id":100}]}' > "$tmp/runs.json"
out=$(run 100 || true); grep -q "Waiting for earlier run(s): 50" <<<"$out" || fail "earlier run ignored: $out"
echo '{"workflow_runs":[{"id":100}]}' > "$tmp/runs.json"
run 100 >/dev/null || fail "run waited for itself"
echo "wait-for-turn tests passed"
