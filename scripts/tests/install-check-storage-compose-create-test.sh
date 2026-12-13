#!/usr/bin/env bash
# A project made by import-compose must be created before it is deployed (#2476).
#   bash scripts/tests/install-check-storage-compose-create-test.sh
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
script="$repo/scripts/ci/release-install-check.sh"
fail_test() { echo "FAIL: $*" >&2; exit 1; }

body=$(sed -n '/^storage_deploy_apps() {/,/^}/p' "$script")
after_import=$(sed -n '/automaton import-compose/,$p' <<< "$body")
create_line=$(grep -n '^automaton create --runner restored-$run_id\b' <<< "$after_import" | head -1 | cut -d: -f1)
deploy_line=$(grep -n '^automaton deploy' <<< "$after_import" | head -1 | cut -d: -f1)
[[ -n "$create_line" ]] || fail_test 'the imported Compose project is deployed without automaton create --runner'
[[ -n "$deploy_line" && "$create_line" -lt "$deploy_line" ]] || fail_test 'automaton create must run before automaton deploy'

echo 'install-check-storage-compose-create-test: ok'
