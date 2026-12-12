#!/usr/bin/env bash
# Without the CI_STORAGE_* secrets a full install check fails and a quick one skips the storage restore (#2470).
#   bash scripts/tests/install-check-storage-secrets-test.sh
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
script="$repo/scripts/ci/release-install-check.sh"
fail_test() { echo "FAIL: $*" >&2; exit 1; }

source <(sed -n '/^# step-selection:begin/,/^# step-selection:end/p' "$script")
source <(sed -n '/^check_storage_restore() {/,/^}/p' "$script")
unset CI_STORAGE_ENDPOINT CI_STORAGE_BUCKET CI_STORAGE_ACCESS_KEY CI_STORAGE_SECRET_KEY
summary() { summary_lines+="$*"$'\n'; }
fail() { echo "failed: $*"; exit 1; }
summary_lines=

DEPTH=full
out=$(check_storage_restore 2>&1) && fail_test 'full depth must fail without the storage secrets'
[[ "$out" == *'CI_STORAGE_*'* ]] || fail_test 'the failure must name the secrets'

DEPTH=quick
check_storage_restore || fail_test 'quick depth must skip without the storage secrets'
[[ "$summary_lines" == *'restore from storage: not run'* ]] || fail_test 'quick must say the restore did not run'

echo 'install-check-storage-secrets-test: ok'
