#!/usr/bin/env bash
# agent-pr-review.yml (#2069): the queue job answers pull_request on a GitHub-hosted runner
# and dispatches; the review job runs only on workflow_dispatch on our agent runners, posts
# the main review before the security pass, and never merges.
set -euo pipefail
f=$(cd "$(dirname "$0")/../.." && pwd)/.github/workflows/agent-pr-review.yml
fail() { echo "FAIL: $1"; exit 1; }
scope() { awk '/^  '"$1"':/{p=1;next} /^  [a-z]+:/{p=0} p' "$f"; }
# Captured once: piping scope into grep -q races SIGPIPE under pipefail.
queued=$(scope queue); reviewed=$(scope review)
grep -q 'types: \[opened, reopened, ready_for_review\]' "$f" || fail "pull_request trigger is not opened/reopened/ready_for_review"
grep -q 'branches: \[main\]' "$f" || fail "pull_request trigger is not scoped to main"
grep -q 'workflow_dispatch:' "$f" || fail "no workflow_dispatch trigger"
for i in pr issue review_cli review_model; do grep -q "^      $i:" "$f" || fail "no $i input"; done
grep -q 'run-name:.*pull_request.number.*inputs.pr' "$f" || fail "run title does not carry the PR number"
grep -q "if: github.event_name == 'pull_request'" <<<"$queued" || fail "queue is not pull_request-only"
grep -qF 'runs-on: ubuntu-24.04' <<<"$queued" || fail "queue is not on a GitHub-hosted runner"
grep -q 'runs-on:.*self-hosted' <<<"$queued" && fail "queue may run on self-hosted"
grep -q 'actions: write' <<<"$queued" || fail "queue cannot dispatch"
grep -q "if: github.event_name == 'workflow_dispatch'" <<<"$reviewed" || fail "review is not dispatch-only"
grep -qF 'runs-on: [self-hosted, agent]' <<<"$reviewed" || fail "review is not on our agent runners"
grep -q 'group: pr-review-.*inputs.pr' <<<"$reviewed" || fail "review runs for one PR do not serialize"
grep -q 'checkout' <<<"$reviewed" && fail "review checks out code onto the self-hosted runner"
grep -q 'gh workflow run agent-pr-review.yml' "$f" || fail "queue does not dispatch the review run"
grep -q -- '--ref' "$f" && fail "dispatch pins a ref instead of the default branch"
grep -q 'not on the default branch yet' "$f" || fail "no graceful skip before merge"
grep -qF 'contents/.github/workflows/agent-pr-review.yml?ref=$DEFAULT_BRANCH' "$f" || fail "graceful skip is not gated on the file missing from the default branch"
grep -q 'rzvdaniel|rzvdaniel-bot' "$f" || fail "agent logins missing"
grep -q "dependabot\[bot\].*app/dependabot" "$f" || fail "dependabot logins missing"
grep -qF 'queues nothing: author $AUTHOR is not an agent login' "$f" || fail "non-agent PRs are not skipped"
grep -q 'AGENT_REVIEW_CLI: ${{ inputs.review_cli || vars.AGENT_CLI }}' "$f" || fail "review tool does not fall back to AGENT_CLI"
grep -q 'AGENT_REVIEW_MODEL: ${{ inputs.review_model || vars.AGENT_MODEL }}' "$f" || fail "review model does not fall back to AGENT_MODEL"
main_at=$(grep -n 'run_piece review-main.md' "$f" | cut -d: -f1)
sec_at=$(grep -n 'run_piece review-security.md' "$f" | cut -d: -f1)
[ -n "$main_at" ] && [ -n "$sec_at" ] && [ "$main_at" -lt "$sec_at" ] || fail "security pass does not run after the main review"
grep -q '\[ "\$tier" = high \]' "$f" || fail "separate security pass is not high-tier-only"
grep -q -- '--merge' "$f" && fail "review may merge"
# The finish side of #2069: yield only to a started dispatch for the PR, else start reviewers as before.
g=$(cd "$(dirname "$0")/../.." && pwd)/.agents/tools/agent-issue-finish.sh
grep -q 'endswith(' "$g" || fail "finish does not match the review run title"
grep -q 'select(.status == \\"in_progress\\")' "$g" || fail "finish yields to runs that never started"
grep -q 'select(.event == \\"workflow_dispatch\\")' "$g" || fail "finish yields to queue runs"
grep -qF 'gh run watch "$review_run"' "$g" || fail "finish does not wait for the review run"
echo "agent-pr-review-workflow-test: ok"
