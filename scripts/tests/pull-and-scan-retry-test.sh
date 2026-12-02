#!/usr/bin/env bash
# Retry tests: the ZAP scan wrapper in scripts/ci/release-scan.sh and the image pull in scripts/install-automaton.sh (#2014).
#   bash scripts/tests/pull-and-scan-retry-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
fail_test() { echo "FAIL: $*" >&2; exit 1; }

source <(sed -n '/^# zap-retry:begin/,/^# zap-retry:end/p' "$repo/scripts/ci/release-scan.sh")
source <(sed -n '/^# pull-retry:begin/,/^# pull-retry:end/p' "$repo/scripts/install-automaton.sh")

# ZAP: exit 3 and no report twice fails; once then a report passes.
calls=0; ok_after=99
fake_zap() { calls=$((calls + 1)); echo "run $calls"; if (( calls > ok_after )); then echo '{}' > "$work/z.json"; return 0; fi; return 3; }
ok_after=99; calls=0; rm -f "$work/z.json"
rc=0; run_zap_with_retry "$work/z.json" "$work/z.log" fake_zap 2>/dev/null || rc=$?
[[ "$rc" == 3 && "$calls" == 2 && ! -s "$work/z.json" ]] || fail_test "two misses: rc=$rc calls=$calls"
ok_after=1; calls=0; rm -f "$work/z.json"
rc=0; run_zap_with_retry "$work/z.json" "$work/z.log" fake_zap 2>/dev/null || rc=$?
[[ "$rc" == 0 && "$calls" == 2 && -s "$work/z.json" ]] || fail_test "one miss: rc=$rc calls=$calls"
ok_after=0; calls=0; rm -f "$work/z.json"
run_zap_with_retry "$work/z.json" "$work/z.log" fake_zap 2>/dev/null || true
[[ "$calls" == 1 ]] || fail_test "report on first try must not rerun: calls=$calls"

# Pull: fails twice then succeeds; fails every time with the message.
export PULL_RETRY_WAIT_SECONDS=0
pulls=0; fail_until=2
compose=(fake_compose)
fake_compose() { [[ "$1" == pull ]] || return 0; pulls=$((pulls + 1)); (( pulls > fail_until )); }
pull_images 2>/dev/null || fail_test "pull should succeed on third try"
[[ "$pulls" == 3 ]] || fail_test "pulls=$pulls"
pulls=0; fail_until=99
if pull_images 2>"$work/err"; then fail_test "pull should fail when every try fails"; fi; err=$(cat "$work/err")
[[ "$pulls" == 3 && "$err" == *"image download failed after 3 tries"* ]] || fail_test "pulls=$pulls err=$err"

# Install check: a failed pull in the install log stops wait_healthy at once, not after 45 minutes.
source <(sed -n '/^# healthy-wait:begin/,/^# healthy-wait:end/p' "$repo/scripts/ci/release-install-check.sh")
domain=example.test HEALTHY_POLL_SECONDS=0 GAVE_UP_CHECK_EVERY=1
curl() { echo 000; }
on_failure() { :; }
fail() { echo "$*" >&2; exit 1; }
remote() { grep -q 'image download failed after' "$work/install.log"; }
echo 'Error: image download failed after 3 tries.' > "$work/install.log"
start=$(date +%s); rc=0
( HEALTHY_WAIT_SECONDS=60; wait_healthy ) 2>"$work/err" || rc=$?
[[ "$rc" != 0 && "$(cat "$work/err")" == *"image download failed"* && $(( $(date +%s) - start )) -lt 30 ]] \
    || fail_test "failed pull must stop wait_healthy early: rc=$rc err=$(cat "$work/err")"
# Without that line it keeps waiting until the deadline and fails with the 45-minute message.
: > "$work/install.log"; rc=0
( HEALTHY_WAIT_SECONDS=1; wait_healthy ) 2>"$work/err" || rc=$?
[[ "$rc" != 0 && "$(cat "$work/err")" == *"did not become healthy"* ]] || fail_test "no failed pull must wait for the deadline: err=$(cat "$work/err")"
echo ok
