#!/usr/bin/env bash
# api-checks.sh waits and signs in again when the API's sign-in limit answers 429, and still fails when it stays.
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
sed -n '/^login() {/,/^}/p' "$repo/scripts/ci/api-checks.sh" >"$tmp/login.sh"
run() { # run ANSWERS...: the token login prints, with the API answering these codes in turn
    printf '%s\n' "$@" >"$tmp/answers"; : >"$tmp/calls"
    work=$tmp LOGIN_WAIT_SECONDS=0 bash -euo pipefail -c '
        api_call() { echo x >>"$work/calls"; echo "{\"accessToken\":\"t\"}" >"$work/resp"; sed -n "$(wc -l <"$work/calls")p" "$work/answers"; }
        . "$work/login.sh"; login a@example.invalid secret' 2>"$tmp/err"
}
[[ "$(run 429 429 200)" == t ]] || { echo "FAIL a login after two 429 answers"; exit 1; }
if run 429 429 429 429 >/dev/null; then echo "FAIL a limit that stays must fail"; exit 1; fi
grep -q 'got 429' "$tmp/err" || { echo "FAIL the message names the 429"; exit 1; }
if run 401 200 >/dev/null; then echo "FAIL a wrong password must not be tried again"; exit 1; fi
if grep -E "curl.*-X POST.*/api/Account/LoginUser" "$repo"/scripts/ci/{release-install-check,destructive-checks}.sh | grep -v -- '--retry 3'; then
    echo "FAIL these sign-ins do not wait for the limit"; exit 1
fi
echo ok
