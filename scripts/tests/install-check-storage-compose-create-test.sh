#!/usr/bin/env bash
# A project made by import-compose must be created before it is deployed, with only options create defines (#2476).
#   bash scripts/tests/install-check-storage-compose-create-test.sh
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
script="$repo/scripts/ci/release-install-check.sh"
fail_test() { echo "FAIL: $*" >&2; exit 1; }

body=$(sed -n '/^storage_deploy_apps() {/,/^}/p' "$script")
after_import=$(sed -n '/automaton import-compose/,$p' <<< "$body")
create_line=$(grep -n '^automaton create\b' <<< "$after_import" | head -1 | cut -d: -f1)
deploy_line=$(grep -n '^automaton deploy' <<< "$after_import" | head -1 | cut -d: -f1)
[[ -n "$create_line" ]] || fail_test 'the imported Compose project is deployed without automaton create'
[[ -n "$deploy_line" && "$create_line" -lt "$deploy_line" ]] || fail_test 'automaton create must run before automaton deploy'

defined=$(grep -o 'new Option<[^>]*>(\[\?"--[a-z-]*"' "$repo/src/Automaton.Cli/Commands/CreateCommand.cs" | grep -o '"--[a-z-]*"' | tr -d '"')
for opt in $(grep '^automaton create\b' <<< "$body" | grep -o ' --[a-z-]*'); do
  grep -qx -- "$opt" <<< "$defined" || fail_test "automaton create is passed $opt, which CreateCommand.cs does not define"
done

grep -q 'docker logs.*' <<< "$body" && grep -q 'automaton-self-hosted' <<< "$body" || fail_test 'a failed Compose deploy must print the Runner log'
grep -qF -- "--runner restored-\$run_id" <<< "$body" && ! grep -qF -- "restored-\\\$run_id" <<< "$body" || fail_test "the deploy must pass the local run id to the remote shell"

echo 'install-check-storage-compose-create-test: ok'
