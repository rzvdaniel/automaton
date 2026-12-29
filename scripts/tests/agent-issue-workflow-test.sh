#!/usr/bin/env bash
# agent-issue.yml: review settings come from the dispatch inputs; the tool falls back to the implementation tool, the model never does (#2119); finish runs on our agent runners (#2043).
set -euo pipefail
w=$(cd "$(dirname "$0")/../.." && pwd)/.github/workflows
f=$w/agent-issue.yml
fail() { echo "FAIL: $1"; exit 1; }
! grep -E 'vars\.AGENT_(REVIEW_CLI|REVIEW_MODEL|FINISH_RUNNER)' "$f" >/dev/null || fail "retired repo variable still read"
grep -q 'AGENT_REVIEW_CLI: ${{ inputs.review_cli || inputs.agent_cli' "$f" || fail "review tool does not fall back to the implementation tool"
grep -qE 'AGENT_REVIEW_MODEL: \$\{\{ inputs\.review_model \}\}[[:space:]]*$' "$f" || fail "review model must be the dispatch input only, so an unnamed one defaults to opus"
awk '/^  finish:/{p=1;next} /^  [a-z]+:/{p=0} p&&/runs-on:/' "$f" | grep -qF 'runs-on: [self-hosted, agent]' || fail "finish is not on [self-hosted, agent]"
! grep -q 'github-hosted' "$f" || fail "hosted-runner step remains"
job() { awk -v j="  $2:" '$0==j{p=1;next} /^  [a-z][a-z-]*:/{p=0} p' "$w/$1"; }
job agent-issue.yml run | grep -qF 'group: agent-run-${{ inputs.repo }}-${{ inputs.number }}' || fail "implementation runs of different issues share a concurrency group"
upgrade=$(job server-release.yml upgrade-test-server)
grep -qF 'shell: bash .agents/tools/test-server-lock.sh exclusive bash -euo pipefail {0}' <<<"$upgrade" || fail "the upgrade does not take the exclusive test server lock"
grep -qF 'group: agent' <<<"$upgrade" && job verify-release.yml verify | grep -qE 'group: agent$' || fail "the upgrade and the verification no longer share a group"
job verify-release.yml verify | grep -qF 'PROMPT_FILE: .agents/jobs/verify-release.md' || fail "the verification prompt no longer selects the exclusive lock in agent-run.sh"
echo "agent-issue-workflow-test: ok"
