#!/usr/bin/env bash
# update-automaton.sh and install-automaton.sh wait for the install lock, then give up with the old message.
# Touches only a temp directory.
#   scripts/tests/update-lock-wait-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

for script in update install; do
    sed -n '/^exec 9>\/run\/lock\/automaton-install.lock/,/^flock /p' "$repo/scripts/$script-automaton.sh" \
        | sed "s|/run/lock/automaton-install.lock|$work/lock|" > "$work/$script.snippet"
    [[ $(wc -l < "$work/$script.snippet") == 2 ]] || fail "$script: lock lines not found"
    echo 'echo ran' >> "$work/$script.snippet"

    (exec 8>"$work/lock"; flock 8; sleep 5) &
    holder=$!
    sleep 1
    out=$(bash "$work/$script.snippet" 2>&1) || fail "$script: did not wait for the lock: $out"
    [[ "$out" == ran ]] || fail "$script: unexpected output: $out"
    wait "$holder"

    (exec 8>"$work/lock"; flock 8; sleep 4) &
    holder=$!
    sleep 1
    rc=0
    out=$(AUTOMATON_LOCK_WAIT_SECONDS=1 bash "$work/$script.snippet" 2>&1) || rc=$?
    [[ $rc == 1 && "$out" == Another* ]] || fail "$script: expected old message, got rc=$rc: $out"
    wait "$holder"
done
echo PASS
