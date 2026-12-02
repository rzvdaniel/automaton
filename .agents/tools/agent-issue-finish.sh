#!/usr/bin/env bash
# Last step of agent-issue.yml (#2034). For each open agent/<N>- PR of the issue: wait for CI, start the missing
# review / security pass when only those fail, merge through the gate. Then settle the card: it follows its own PR
# only. Merged -> Done. Anything else (open, closed unmerged, no PR) -> Inbox with a comment naming the failing gate lines.
# STEP=review (reviews and merge only), settle (move the card only) or all (default; tests).
# Env: AGENT_REPO (owner/repo), NUMBER (issue number), RUN_URL (optional), RESULT (implement job result, optional).
set -uo pipefail
tools=$(cd "$(dirname "$0")" && pwd)
repo=${AGENT_REPO:?}; number=${NUMBER:?}
board=${AGENT_BOARD_TOOL:-$tools/agent-board.sh}
prs_json() { gh pr list -R "$repo" --state "$1" --limit 100 --json number,headRefName,author \
  -q ".[] | select(.headRefName | startswith(\"agent/$number-\")) | select(.author.login == \"rzvdaniel\" or .author.login == \"rzvdaniel-bot\") | .number"; }
review_run_for() { # newest running agent-pr-review.yml dispatch covering PR $1 (empty when none; #2069)
  # Only a started run yields: a queued one may never start (the runner group may not
  # list this workflow yet), and then finish starts the reviewers itself as before.
  gh run list -R "$repo" -w agent-pr-review.yml --limit 30 --json databaseId,displayTitle,status,event \
    -q "[.[] | select(.event == \"workflow_dispatch\") | select(.status == \"in_progress\") | select((.displayTitle // \"\") | endswith(\"#$1\"))][0].databaseId // empty" 2>/dev/null || true
}
gate_lines=""
step=${STEP:-all}
if [ "$step" != settle ]; then
for pr in $(prs_json open); do
  # CI on a new PR is usually still running; the gate fails on an empty or pending list.
  timeout 30m gh pr checks "$pr" -R "$repo" --watch >/dev/null 2>&1 || true
  out=$(python3 "$tools/merge-gate.py" "$pr" --repo "$repo" 2>&1) && { python3 "$tools/merge-gate.py" "$pr" --repo "$repo" --merge >/dev/null 2>&1 || true; continue; }
  # Start reviewers only when review and/or security fail and nothing else does (a traceback has no FAIL rows).
  if grep -q -E '^FAIL +(review|security):' <<<"$out" && ! grep '^FAIL ' <<<"$out" | grep -qv -E '^FAIL +(review|security):'; then
    # agent-pr-review.yml queues reviews at PR open (#2069); when its run is still in
    # flight, wait for it instead of starting a second set of reviewers.
    review_run=$(review_run_for "$pr")
    if [ -n "$review_run" ]; then
      echo "agent-issue-finish: PR $pr has an in-flight review run ($review_run); waiting for it"
      timeout 45m gh run watch "$review_run" -R "$repo" --exit-status >/dev/null 2>&1 || true
    elif [ "${AGENT_REVIEW_CLI:-claude}" = claude ]; then
      echo "agent-issue-finish: PR $pr lacks only review/security; starting reviewers"
      # Claude Code starts one automaton-reviewer subagent per missing piece and merges through the gate.
      PROMPT_FILE=.agents/jobs/finish-pr.md AGENT_REPO="$repo" AGENT_CLI=claude AGENT_MODEL=${AGENT_REVIEW_MODEL:-sonnet} \
        ISSUE_URL="https://github.com/$repo/issues/$number" \
        PR_URL="https://github.com/$repo/pull/$pr" bash "$tools/agent-run.sh" || true
    else
      echo "agent-issue-finish: PR $pr lacks only review/security; starting reviewers"
      # Tools without subagents (agy, muse): each missing piece is its own fresh run, so the two reviews stay independent.
      for piece in review security; do
        grep -q -E "^FAIL +$piece:" <<<"$out" || continue
        job=review-main.md; [ "$piece" = security ] && job=review-security.md
        PROMPT_FILE=.agents/jobs/$job AGENT_REPO="$repo" AGENT_CLI="$AGENT_REVIEW_CLI" AGENT_MODEL=${AGENT_REVIEW_MODEL:-gemini-4-neon-high} \
          ISSUE_URL="https://github.com/$repo/issues/$number" \
          PR_URL="https://github.com/$repo/pull/$pr" bash "$tools/agent-run.sh" || true
      done
    fi
  fi
  out=$(python3 "$tools/merge-gate.py" "$pr" --repo "$repo" --merge 2>&1) || gate_lines+="PR #$pr: $(grep -E '^FAIL ' <<<"$out" | head -10 | tr '\n' ';')"$'\n'
done
fi
[ "$step" = review ] && exit 0

# Settle: the card follows its own PR only.
merged=$(prs_json merged | head -1)
if [ -n "$merged" ]; then
  "$board" move "$repo" "$number" Done || true
else
  open=$(prs_json open | head -1)
  if [ -z "$gate_lines" ]; then
    for pr in $(prs_json open); do
      out=$(python3 "$tools/merge-gate.py" "$pr" --repo "$repo" 2>&1) || gate_lines+="PR #$pr: $(grep -E '^FAIL ' <<<"$out" | head -10 | tr '\n' ';')"$'\n'
    done
  fi
  if [ -n "$open" ] || [ -n "$gate_lines" ]; then
    why="the merge gate still fails:"$'\n'"${gate_lines:-no gate output}"
  elif [ -n "$(prs_json closed | head -1)" ]; then
    why="its pull request was closed without merging."
  else
    why="the run ended without an agent/$number- pull request (implement job: ${RESULT:-unknown})."
  fi
  gh issue comment "$number" -R "$repo" --body "Agent run ${RUN_URL:-}: not merged. Moved to Inbox, it needs the owner: $why Comment here and move the card to Ready for agents to let it run again." >/dev/null || true
  "$board" move "$repo" "$number" Inbox || true
fi
# Start Agent Keeper's Pick up now (#1953); the 10-minute timer stays as the safety net.
"$board" kick "$repo" "$number" || true
exit 0
