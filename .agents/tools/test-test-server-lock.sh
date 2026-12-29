#!/usr/bin/env bash
set -euo pipefail
lock_sh=$(cd "$(dirname "$0")" && pwd)/test-server-lock.sh
t=$(mktemp -d); trap 'touch "$t"/go-{a,b,c,x,k,y,d}; wait; rm -rf "$t"' EXIT
export TEST_SERVER_LOCK="$t/lock" T="$t"
fail() { echo "FAIL: $1"; exit 1; }
hold() { bash "$lock_sh" "$2" bash -c 'touch "$T/in-$1"; until [ -e "$T/go-$1" ]; do sleep 0.05; done; touch "$T/out-$1"' _ "$1" 2> "$t/log-$1" & }
until_file() { for _ in $(seq 200); do [ -e "$t/$1" ] && return 0; sleep 0.05; done; fail "$2"; }
until_waiting() { for _ in $(seq 200); do grep -q "waiting for" "$t/log-$1" 2>/dev/null && return 0; sleep 0.05; done; fail "$1 does not say that it waits"; }

hold a shared; until_file in-a "the first run did not start"
hold b shared; until_file in-b "two shared runs do not run together"
hold x exclusive; until_waiting x
hold c shared; until_waiting c
touch "$t/go-a"; until_file out-a "run a did not end"; sleep 0.3
[ ! -e "$t/in-x" ] || fail "the exclusive run started beside a shared one"
[ ! -e "$t/in-c" ] || fail "a new shared run passed a waiting exclusive one"
touch "$t/go-b"; until_file in-x "the exclusive run did not start after the shared ones"
sleep 0.3; [ ! -e "$t/in-c" ] || fail "a shared run started beside the exclusive one"
touch "$t/go-x"; until_file in-c "the waiting shared run did not start"
touch "$t/go-c"; wait

hold k exclusive; killed=$!; until_file in-k "k did not start"
hold y shared; until_waiting y
kill -9 "$killed"; until_file in-y "a killed holder kept the lock"
touch "$t/go-k" "$t/go-y"; wait || true

bash "$lock_sh" shared bash -c '(until [ -e "$T/go-d" ]; do sleep 0.05; done) > /dev/null 2>&1 &'
timeout 10 bash "$lock_sh" exclusive true || fail "a left-over process kept the lock"

rc=0; bash "$lock_sh" shared bash -c 'exit 7' || rc=$?; [ "$rc" = 7 ] || fail "exit code lost: $rc"
rc=0; bash "$lock_sh" nonsense true 2>/dev/null || rc=$?; [ "$rc" = 2 ] || fail "wrong mode accepted"
echo "test-test-server-lock: ok"
