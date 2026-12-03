#!/usr/bin/env bash
# Runs the upgrade path and the fresh install + restore path of the release install check at the same time, each on its
# own short-lived server (#2125). Waits for both, so one failing path never leaves the other server running; then deletes
# every server of the run. Exits 1 and names each failed path.
# CHECK_SCRIPT (default: release-install-check.sh beside this file) is replaceable for tests.
set -uo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
check_script="${CHECK_SCRIPT:-$here/release-install-check.sh}"
paths=(upgradepath freshpath)
declare -A pids=()
logdir=$(mktemp -d)

for p in "${paths[@]}"; do
    # Each line carries its path name, so the shared log stays readable.
    ( bash "$check_script" "$p" 2>&1; echo "$?" > "$logdir/$p.rc" ) | sed -u "s/^/[$p] /" &
    pids[$p]=$!
done
for p in "${paths[@]}"; do wait "${pids[$p]}" || true; done

failed=()
for p in "${paths[@]}"; do
    [[ "$(cat "$logdir/$p.rc" 2>/dev/null || echo 1)" == 0 ]] || failed+=("$p")
done
rm -rf -- "$logdir"

RUN_ID="${RUN_ID:-}" bash "$here/delete-run-resources.sh" || true
if (( ${#failed[@]} > 0 )); then
    echo "::error::Install check failed on: ${failed[*]}"
    [[ -z "${GITHUB_STEP_SUMMARY:-}" ]] || echo "- **Failed path(s): ${failed[*]}**" >> "$GITHUB_STEP_SUMMARY"
    exit 1
fi
echo "Both paths passed (${paths[*]})"
