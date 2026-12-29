#!/usr/bin/env bash
# agent-issue.yml: review settings come from the dispatch inputs; the tool falls back to the implementation tool, the model never does (#2119); finish runs on our agent runners (#2043).
set -euo pipefail
f=$(cd "$(dirname "$0")/../.." && pwd)/.github/workflows/agent-issue.yml
fail() { echo "FAIL: $1"; exit 1; }
! grep -E 'vars\.AGENT_(REVIEW_CLI|REVIEW_MODEL|FINISH_RUNNER)' "$f" >/dev/null || fail "retired repo variable still read"
grep -q 'AGENT_REVIEW_CLI: ${{ inputs.review_cli || inputs.agent_cli' "$f" || fail "review tool does not fall back to the implementation tool"
grep -qE 'AGENT_REVIEW_MODEL: \$\{\{ inputs\.review_model \}\}[[:space:]]*$' "$f" || fail "review model must be the dispatch input only, so an unnamed one defaults to opus"
awk '/^  finish:/{p=1;next} /^  [a-z]+:/{p=0} p&&/runs-on:/' "$f" | grep -qF 'runs-on: [self-hosted, agent]' || fail "finish is not on [self-hosted, agent]"
! grep -q 'github-hosted' "$f" || fail "hosted-runner step remains"
if grep -rn "AGENT_PICKUP_" "$(dirname "$f")" "$(dirname "$f")/../../.agents/tools"; then fail "the retired Pick up settings are used again (#2797)"; fi
echo "agent-issue-workflow-test: ok"
