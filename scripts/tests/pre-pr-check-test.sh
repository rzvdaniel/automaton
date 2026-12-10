#!/usr/bin/env bash
# #2343: the pre-PR script runs the tests.yml 'scripts' steps for scripts/docker/workflow changes and refuses a draft without proof.
set -uo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
script=$root/scripts/ci/pre-pr-check.sh
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failures=0
expect() { # name expected-exit command...
  local name=$1 want=$2; shift 2
  "$@" >"$tmp/out" 2>&1; local got=$?
  if [ "$got" = "$want" ]; then echo "ok   $name"; else echo "FAIL $name (exit $got, wanted $want)"; sed 's/^/     /' "$tmp/out"; failures=1; fi
}
has() { grep -q -- "$2" "$tmp/out" && echo "ok   $1" || { echo "FAIL $1"; sed 's/^/     /' "$tmp/out"; failures=1; }; }

cat >"$tmp/tests.yml" <<'YML'
jobs:
  scripts:
    name: Migration script tests
    steps:
      - uses: actions/checkout@v4
      - run: echo first-step
      - run: |
          sudo apt-get install -y something
          echo block-step
  other:
    steps:
      - run: echo other-job-step
YML
printf 'scripts/foo.sh\n' >"$tmp/changed"
export PRE_PR_WORKFLOW=$tmp/tests.yml

expect "scripts change runs the listed steps" 0 bash "$script" --changed "$tmp/changed"
has "first step ran" "PASS  echo first-step"
has "block step ran" "PASS  echo block-step"
grep -q "other-job-step" "$tmp/out" && { echo "FAIL steps of other jobs ran"; failures=1; } || echo "ok   other jobs not run"

printf '      - run: echo added-step\n' >>"$tmp/tests.yml.add"
sed -i 's/^  other:/      - run: echo added-step\n  other:/' "$tmp/tests.yml"
expect "a step added to tests.yml is run" 0 bash "$script" --changed "$tmp/changed"
has "added step ran" "PASS  echo added-step"

sed -i 's/echo first-step/false/' "$tmp/tests.yml"
expect "a failing step fails the run" 1 bash "$script" --changed "$tmp/changed"
has "failure named" "FAIL  false"

printf 'README.md\n' >"$tmp/changed"
expect "docs-only change runs no script tests" 0 bash "$script" --changed "$tmp/changed"
grep -q "Migration script tests" "$tmp/out" && { echo "FAIL docs change ran script tests"; failures=1; } || echo "ok   docs change skips them"

printf 'src/Automaton.Cli/Program.cs\n' >"$tmp/changed"
printf '**How verified:**\nit works\n\n**Risk:** low\n' >"$tmp/draft"
expect "draft without proof is refused" 1 bash "$script" --changed "$tmp/changed" --body "$tmp/draft"
has "gate message" "FAIL  proof: How verified lacks"

printf '**How verified:**\n```\n$ cmd\nok\n```\n\n**Risk:** low\n' >"$tmp/draft"
expect "draft with proof passes" 0 bash "$script" --changed "$tmp/changed" --body "$tmp/draft"

exit $failures
