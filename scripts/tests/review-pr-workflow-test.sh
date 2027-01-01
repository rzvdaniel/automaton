#!/usr/bin/env bash
# review-pr.yml (#2128): only the record job reads the reviewer's token, it runs no agent and no pull request code, and nobody can hand in a verdict.
set -euo pipefail
workflows=$(cd "$(dirname "$0")/../.." && pwd)/.github/workflows
f=$workflows/review-pr.yml
fail() { echo "FAIL: $1"; exit 1; }
job() { awk -v job="$1" '$0 == "  " job ":" {p=1; next} /^  [a-z]+:/ {p=0} p' "$f"; }
[ "$(grep -rl 'secrets.AGENT_WARDEN_GH_TOKEN' "$workflows" | xargs -n1 basename)" = review-pr.yml ] || fail "another workflow reads the reviewer's token"
[ "$(grep -c 'secrets.AGENT_WARDEN_GH_TOKEN' "$f")" = 1 ] || fail "the token is read more than once"
job record | grep -q 'secrets.AGENT_WARDEN_GH_TOKEN' || fail "the record job does not read the token"
job record | grep -q 'environment: review-records' || fail "the record job is outside the environment"
! job record | grep -qE 'agent-run|claude|CLAUDE|self-hosted' || fail "the record job runs an agent"
! job review | grep -qE 'self-hosted|environment:' || fail "the review runs on our machines or reaches the environment"
job review | grep -q "github.ref == 'refs/heads/main'" || fail "the review can run from a branch"
inputs=$(awk '/^    inputs:/{p=1;next} /^[a-z]/{p=0} p&&/^      [a-z]+:$/{gsub(/[ :]/,"");print}' "$f" | sort | tr '\n' ' ')
[ "$inputs" = "kind model pr repo request " ] || fail "unexpected inputs: $inputs"
! grep -qE '^ +(pull_request|push|workflow_run|issue_comment)[a-z_]*:' "$f" || fail "something other than a dispatch starts it"
echo "review-pr-workflow-test: ok"
