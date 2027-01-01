#!/usr/bin/env bash
# review-pr.yml (#2128): only the record job reads the reviewer's token, it runs no agent and no pull request code, and nobody can hand in a verdict.
# REVIEW_PR_WORKFLOW: another copy of the file to check (this test uses it to prove that it notices each weakening).
set -euo pipefail
workflows=$(cd "$(dirname "$0")/../.." && pwd)/.github/workflows
f=${REVIEW_PR_WORKFLOW:-$workflows/review-pr.yml}
fail() { echo "FAIL: $1"; exit 1; }
text() { tr -d '\r' < "$f" | grep -vE '^ *(#|$)'; }
block() { text | awk -v head="$1" '$0 == head {p=1; next} /^[a-z]/ {p=0} p'; }
job() { text | awk -v job="$1" '$0 == "  " job ":" {p=1; next} /^  [A-Za-z0-9_-]+:/ {p=0} p'; }
keys() { grep -oE "^ {$1}[A-Za-z0-9_-]+:" | tr -d ' :' | sort | tr '\n' ' '; }
[ "$(block on: | keys 2)" = "workflow_dispatch " ] || fail "something other than a dispatch starts it"
[ "$(block on: | keys 6)" = "kind model pr repo request " ] || fail "unexpected inputs: $(block on: | keys 6)"
[ "$(block jobs: | keys 2)" = "record review " ] || fail "unexpected jobs"
[ "$(text | grep -c 'permissions:')" = 1 ] && ! block permissions: | grep -qv ': read$' || fail "more than read permissions"
! grep -rlE 'AGENT_WARDEN_GH_TOKEN' "$workflows" "$f" >/dev/null || fail "a workflow reads the token from the repository secrets"
others=$(grep -rl 'REVIEW_RECORD_TOKEN' "$workflows" | grep -v '/review-pr.yml$' || true)
[ -z "$others" ] || fail "another workflow reads the reviewer's token: $others"
[ "$(text | grep -cE 'secrets[^A-Za-z]+REVIEW_RECORD_TOKEN')" = 1 ] || fail "the token is not read exactly once"
job record | grep -q 'AUTOMATON_REVIEW_TOKEN: ${{ secrets.REVIEW_RECORD_TOKEN }}' || fail "the record job does not read the token"
job record | grep -qx '    environment: review-records' || fail "the record job is outside the environment"
! job record | grep -qE 'agent-run|claude|CLAUDE|self-hosted|ref:' || fail "the record job runs an agent or checks out something else than main"
! job review | grep -qE 'self-hosted|environment:|toJSON\(secrets|secrets: *inherit' || fail "the review runs on our machines or reaches the environment"
job review | grep -q "if: github.ref == 'refs/heads/main' && contains(fromJSON('\[\"rzvdaniel\",\"rzvdaniel-bot\"\]'), github.actor)" || fail "anyone or any branch can start a review"

if [ -z "${REVIEW_PR_WORKFLOW:-}" ]; then
  t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
  weaken() { # <name> <sed expression>: a changed copy must fail this test
    tr -d '\r' < "$f" | sed -E "$2" > "$t/w.yml"
    ! tr -d '\r' < "$f" | cmp -s - "$t/w.yml" || fail "self-check $1 changed nothing"
    ! REVIEW_PR_WORKFLOW="$t/w.yml" bash "$0" >/dev/null 2>&1 || fail "self-check: $1 is not noticed"
  }
  weaken "a verdict input" 's/^      request:/      review_result:\n        required: false\n      request:/'
  weaken "the token in the review job" "s/^          AGENT_CLI: claude/          X: \${{ secrets['REVIEW_RECORD_TOKEN'] }}/"
  weaken "the repository secret" 's/secrets\.REVIEW_RECORD_TOKEN/secrets.AGENT_WARDEN_GH_TOKEN/'
  weaken "no actor check" 's/ && contains.*github.actor\)//'
  weaken "any branch" "s/github.ref == 'refs.heads.main' && //"
  weaken "write permissions" 's/^  contents: read/  contents: write/'
  weaken "a schedule" 's/^  workflow_dispatch:/  schedule:\n    - cron: "1 1 * * *"\n  workflow_dispatch:/'
  weaken "no environment" '/^    environment:/d'
fi
echo "review-pr-workflow-test: ok"
