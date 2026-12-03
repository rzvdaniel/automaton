#!/usr/bin/env bash
# Last step of agent-issue.yml (#2034). For each open agent/<N>- PR of the issue: wait for CI, if a row other than review/security fails run one fix round (fix-pr.md), then start one
# review run per missing review / security pass, merge through the gate. Then settle the card: it follows its own PR
# only. Merged -> Done. Anything else (open, closed unmerged, no PR) -> Inbox with a comment naming the failing gate lines.
# STEP=review (reviews and merge only), settle (move the card only) or all (default; tests).
# Reviews (#2119): the reviewer writes a fixed JSON result to $REVIEW_RESULT_FILE; this script decides the kind and posts it as a GitHub review
# by rzvdaniel-warden (merge-gate.py --record) of the commit it started on; a malformed or missing result is retried once, then counts as not reviewed.
# Env: AGENT_CLI/AGENT_MODEL (fix round), AGENT_REVIEW_CLI/AGENT_REVIEW_MODEL (reviews; opus for claude when unset), AGENT_REPO (owner/repo), NUMBER (issue number), RUN_URL (optional), RESULT (implement job result, optional).
set -uo pipefail
tools=$(cd "$(dirname "$0")" && pwd)
repo=${AGENT_REPO:?}; number=${NUMBER:?}
board=${AGENT_BOARD_TOOL:-$tools/agent-board.sh}
prs_json() { gh pr list -R "$repo" --state "$1" --limit 100 --json number,headRefName,author \
  -q ".[] | select(.headRefName | startswith(\"agent/$number-\")) | select(.author.login == \"rzvdaniel\" or .author.login == \"rzvdaniel-bot\") | .number"; }
gate_lines=""
step=${STEP:-all}
if [ "$step" != settle ]; then
# One run of a job through agent-run.sh, the same for every tool: run_job <job.md> <cli> <model> <pr>
run_job() {
  PROMPT_FILE=.agents/jobs/$1 AGENT_REPO="$repo" AGENT_CLI="$2" AGENT_MODEL="$3" \
    ISSUE_URL="https://github.com/$repo/issues/$number" PR_URL="https://github.com/$repo/pull/$4" bash "$tools/agent-run.sh" || true
}
# review_piece <job.md> <main|security> <pr>: one fresh reviewer for the commit the PR has now, one retry on a malformed result.
review_piece() {
  local head result attempt rc model="${AGENT_REVIEW_MODEL:-}" cli="${AGENT_REVIEW_CLI:-claude}" fallback="${AGENT_FALLBACK_MODEL:-}"
  # A review that falls back to claude needs a claude model: the named review model only when it is one for claude, else opus.
  if [ "${AGENT_FALLBACK_CLI:-claude}" = claude ]; then fallback=opus; [ "$cli" != claude ] || fallback=${AGENT_REVIEW_MODEL:-opus}; fi
  [ -n "$model" ] || [ "$cli" != claude ] || model=opus
  head=$(gh pr view "$3" -R "$repo" --json headRefOid -q .headRefOid 2>/dev/null) || head=
  [ -n "$head" ] || return 0
  result=$(mktemp)
  for attempt in 1 2; do
    : > "$result"
    REVIEW_RESULT_FILE="$result" AGENT_FALLBACK_MODEL="$fallback" run_job "$1" "$cli" "$model" "$3"
    rc=0; python3 "$tools/merge-gate.py" "$3" --repo "$repo" --record "$2" --result "$result" --commit "$head" || rc=$?
    [ "$rc" = 3 ] || break  # only a missing or malformed result is worth another review
  done
  rm -f "$result"
}
# gate_out <pr>: the gate output (CI on a new or just-pushed PR is usually still running; the gate fails on an empty or pending list)
gate_out() {
  timeout 30m gh pr checks "$1" -R "$repo" --watch >/dev/null 2>&1 || true
  python3 "$tools/merge-gate.py" "$1" --repo "$repo" 2>&1
}
# non_review_rows: FAIL rows other than review and security (a traceback has no FAIL rows)
# A hold row (#2118) and an edited-review row are not fixable by a fix round: the PR stays unmerged with the reason.
non_review_rows() { grep '^FAIL ' <<<"$1" | grep -v -E '^FAIL +(review|security|hold|edited):' || true; }
# One pipeline for every tool (#2116): check, one fix round, review, merge, or Inbox with the reason.
for pr in $(prs_json open); do
  out=$(gate_out "$pr") && { python3 "$tools/merge-gate.py" "$pr" --repo "$repo" --merge >/dev/null 2>&1 || true; continue; }
  if [ -n "$(non_review_rows "$out")" ]; then
    echo "agent-issue-finish: PR $pr fails the gate beyond review/security; one fix round"
    run_job fix-pr.md "${AGENT_CLI:-${AGENT_REVIEW_CLI:-claude}}" "${AGENT_MODEL:-${AGENT_REVIEW_MODEL:-sonnet}}" "$pr"
    out=$(gate_out "$pr") && { python3 "$tools/merge-gate.py" "$pr" --repo "$repo" --merge >/dev/null 2>&1 || true; continue; }
    if [ -n "$(non_review_rows "$out")" ]; then
      gate_lines+="PR #$pr: $(grep -E '^FAIL ' <<<"$out" | head -10 | tr '\n' ';')"$'\n'
      continue
    fi
  fi
  # Only review and/or security fail: one fresh run per missing piece, the same for every tool.
  for piece in review security; do
    # The main review can raise the tier, so the security row is read again after it.
    [ "$piece" = review ] || out=$(python3 "$tools/merge-gate.py" "$pr" --repo "$repo" 2>&1) || true
    grep -q -E "^FAIL +$piece:" <<<"$out" || continue
    job=review-main.md; [ "$piece" = security ] && job=review-security.md
    kind=main; [ "$piece" = security ] && kind=security
    echo "agent-issue-finish: PR $pr lacks $piece; starting a reviewer"
    review_piece "$job" "$kind" "$pr"
  done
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
