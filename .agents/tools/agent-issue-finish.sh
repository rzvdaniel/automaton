#!/usr/bin/env bash
# Last step of agent-issue.yml (#2034). For each open agent/<N>- PR of the issue (#2120): start the main and security reviews at once, without waiting for CI, and wait for both
# and CI; if a row other than review/security fails or a review has Important findings, run a fix round (fix-pr.md, at most two) that gets both; review the new commits
# again (the reviewers get the earlier findings and commit), merge through the gate. Then settle the card: it follows its own PR
# only (a merged PR older than an open or closed one is an earlier round, #2317). Merged -> Done. Anything else (open, closed unmerged, no PR) -> Inbox with a comment naming the failing gate lines.
# A branch install check of the PR head that is still queued or running (#2134): reviews only, no fix round, merge or Inbox; the PR gets a
# "deferred" comment, the card stays Running and install-check-finish.py finishes the job when the check completes.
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
# branch_check <pr>: the release install check dispatched on the PR's head commit: pending, failed or none.
branch_check() {
  local head
  head=$(gh pr view "$1" -R "$repo" --json headRefOid -q .headRefOid 2>/dev/null) && [ -n "$head" ] || { echo none; return; }
  gh run list -R "$repo" --workflow release-install-check.yml --commit "$head" --event workflow_dispatch --limit 20 --json status,conclusion \
    -q 'if any(.[]; .status != "completed") then "pending" elif (.[0].conclusion // "") as $c | ["failure","timed_out","startup_failure"] | index($c) then "failed" else "none" end' 2>/dev/null || echo none
}
# deferred <pr>: this run left the PR to install-check-finish.py.
deferred() {
  gh pr view "$1" -R "$repo" --json comments -q '.comments[] | select(.author.login == "rzvdaniel" or .author.login == "rzvdaniel-bot") | .body' 2>/dev/null |
    grep -q "<!-- automaton-deferred [0-9a-f]* run=${GITHUB_RUN_ID:-local} -->"
}
# defer <pr>: succeeds when the PR's branch check is still running, after saying so on the PR (once per run).
defer() {
  [ "$(branch_check "$1")" = pending ] || return 1
  echo "agent-issue-finish: PR $1 has a running branch check; left to install-check-finish"
  deferred "$1" && return 0
  local head; head=$(gh pr view "$1" -R "$repo" --json headRefOid -q .headRefOid)
  gh pr comment "$1" -R "$repo" --body "The branch install check is still running. The card stays Running until it completes.
<!-- automaton-deferred $head run=${GITHUB_RUN_ID:-local} -->" >/dev/null || true
}
move_failed=0
# move_card <column>: a failed move is retried; if it still fails the card would stay in Running unseen, so say so on the issue and fail the run (#2289).
move_card() {
  local attempt
  for attempt in 1 2 3; do
    "$board" move "$repo" "$number" "$1" && return 0
    sleep "${MOVE_RETRY_DELAY:-5}"
  done
  move_failed=1
  gh issue comment "$number" -R "$repo" --body "Agent run ${RUN_URL:-}: the card could not be moved to $1 after 3 tries and may still show Running. Move it by hand." >/dev/null || true
  return 1
}
gate_lines=""
step=${STEP:-all}
if [ "$step" = skipped ]; then
  gh issue comment "$number" -R "$repo" --body "Agent run ${RUN_URL:-}: the run was skipped (the actor is not allowed to run agents). Moved to Inbox, it needs the owner. Comment here and move the card to Ready for agents to let it run again." >/dev/null || true
  move_card Inbox || exit 1
  exit 0
fi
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
  # A re-review gets the earlier findings and the commit that review saw (#2120).
  local prev="$work/$3.$2.json" prevcommit=""
  [ -s "$prev" ] && prevcommit=$(cat "$work/$3.$2.commit" 2>/dev/null) || prev=
  result=$(mktemp)
  for attempt in 1 2; do
    : > "$result"
    REVIEW_RESULT_FILE="$result" REVIEW_PREVIOUS_FINDINGS="$prev" REVIEW_PREVIOUS_COMMIT="$prevcommit" REVIEW_COMMIT="$head" AGENT_FALLBACK_MODEL="$fallback" run_job "$1" "$cli" "$model" "$3"
    rc=0; python3 "$tools/merge-gate.py" "$3" --repo "$repo" --record "$2" --result "$result" --commit "$head" || rc=$?
    [ "$rc" = 3 ] || break  # only a missing or malformed result is worth another review
  done
  [ "$rc" != 0 ] || { cp "$result" "$work/$3.$2.json"; echo "$head" > "$work/$3.$2.commit"; }
  rm -f "$result"
}
# ci_wait <pr>: CI on a new or just-pushed PR is usually still running; the gate fails on an empty or pending list.
ci_wait() { timeout 30m gh pr checks "$1" -R "$repo" --watch >/dev/null 2>&1 || true; }
gate() { python3 "$tools/merge-gate.py" "$1" --repo "$repo" 2>&1; }
# non_review_rows: FAIL rows other than review and security (a traceback has no FAIL rows)
# A hold row (#2118), an edited-review row and a mergeable row (conflict with main) are not fixable by a fix round: the PR stays unmerged with the reason.
non_review_rows() { grep '^FAIL ' <<<"$1" | grep -v -E '^FAIL +(review|security|hold|edited|mergeable):' || true; }
# important_findings <pr>: the Important findings of the reviews recorded in $work, one line each.
important_findings() {
  python3 - "$work" "$1" <<'PY'
import glob, json, sys
for f in sorted(glob.glob(f"{sys.argv[1]}/{sys.argv[2]}.*.json")):
    try:
        for x in json.load(open(f)).get("findings", []):
            if x.get("severity") == "important":
                print(f"- {x.get('file')}:{x.get('line')} {x.get('summary')}")
    except (ValueError, OSError, AttributeError):
        pass
PY
}
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
# review_and_check <pr>: the reviews for every missing row start at once, without waiting for CI, and run while CI runs (#2120); then the gate
# is read into $out. A re-review (a result of the earlier round exists) gets that round's findings and commit.
review_and_check() {
  local pr=$1 piece started=""
  out=$(gate "$pr") || true
  for piece in review security; do
    grep -q -E "^(FAIL|WAIT) +$piece:" <<<"$out" || continue
    start_piece "$pr" "$piece"; started+=" $piece"
  done
  # A running branch check is not waited for: it can take hours.
  if [ "$(branch_check "$pr")" = pending ]; then wait; [ "$(branch_check "$pr")" = pending ] || ci_wait "$pr"
  else ci_wait "$pr"; wait; fi
  out=$(gate "$pr") || true
  # The main review can raise the tier: a security row that appeared only now starts its review.
  if [[ " $started " != *" security "* ]] && grep -q -E '^(FAIL|WAIT) +security:' <<<"$out"; then
    start_piece "$pr" security; wait; out=$(gate "$pr") || true
  fi
}
start_piece() { # <pr> <review|security>
  local job=review-main.md kind=main
  [ "$2" = security ] && { job=review-security.md; kind=security; }
  echo "agent-issue-finish: PR $1 lacks $2; starting a reviewer"
  review_piece "$job" "$kind" "$1" &
}
# One pipeline for every tool (#2116, #2120): reviews and CI together, then at most two fix rounds for the failing gate rows and the review
# findings together, then the reviews again for the new commits, then merge, or Inbox with the reason.
for pr in $(prs_json open); do
  if [ "$(branch_check "$pr")" != pending ]; then
    out=$(gate "$pr") && { python3 "$tools/merge-gate.py" "$pr" --repo "$repo" --merge >/dev/null 2>&1 || true; continue; }
  fi
  review_and_check "$pr"
  defer "$pr" && continue
  for round in 1 2; do
    rows=$(non_review_rows "$out"); findings=$(important_findings "$pr")
    [ -n "$rows" ] || [ -n "$findings" ] || break
    # A failed branch check gets no fix round and is never run again (#2016): Inbox with the reason.
    [ "$(branch_check "$pr")" != failed ] || break
    echo "agent-issue-finish: PR $pr has failing rows or review findings; fix round $round"
    printf 'Failing gate rows:\n%s\n\nReview findings (Important):\n%s\n' "$rows" "$findings" > "$work/$pr.fix"
    FIX_FINDINGS_FILE="$work/$pr.fix" run_job fix-pr.md "${AGENT_CLI:-${AGENT_REVIEW_CLI:-claude}}" "${AGENT_MODEL:-${AGENT_REVIEW_MODEL:-sonnet}}" "$pr"
    review_and_check "$pr"
    defer "$pr" && continue 2
  done
  out=$(python3 "$tools/merge-gate.py" "$pr" --repo "$repo" --merge 2>&1) || gate_lines+="PR #$pr: $(grep -E '^(FAIL|WAIT) ' <<<"$out" | head -10 | tr '\n' ';')"$'\n'
done
fi
[ "$step" = review ] && exit 0

# Settle: the card follows its own PR only.
merged=$(prs_json merged | sort -n | tail -1)
newer=$( { prs_json open; prs_json closed; } | sort -n | tail -1)
# delivers_whole <pr>: its body has a closing word for the issue or the line "Delivers all of #N" (a PR that must say "Part of" yet finishes the issue).
delivers_whole() {
  gh pr view "$1" -R "$repo" --json body -q .body 2>/dev/null | grep -q -i -E "(^|[^a-z])((close|closes|closed|fix|fixes|fixed|resolve|resolves|resolved):? +|^delivers all of +)(${repo//\//\\/})?#$number([^0-9]|$)"
}
if [ -n "$merged" ] && [ "${newer:-0}" -le "$merged" ] && ! delivers_whole "$merged"; then
  gh issue comment "$number" -R "$repo" --body "Agent run ${RUN_URL:-}: PR #$merged merged but delivers only a part of this issue (it says Part of #$number, not Closes). The issue stays open and the card moved to Inbox. Comment here and move the card to Ready for agents for the next part. @rzvdaniel" >/dev/null || true
  move_card Inbox || true
elif [ -n "$merged" ] && [ "${newer:-0}" -le "$merged" ]; then
  move_card Done || true
else
  # A PR whose branch check is running, or that this run left to install-check-finish.py, keeps its card where it is (#2134).
  for pr in $(prs_json open); do
    if defer "$pr" || deferred "$pr"; then
      echo "agent-issue-finish: PR $pr waits for its branch check; the card stays"
      "$board" kick "$repo" "$number" || true
      exit 0
    fi
  done
  open=$(prs_json open | head -1)
  if [ -z "$gate_lines" ]; then
    for pr in $(prs_json open); do
      if out=$(python3 "$tools/merge-gate.py" "$pr" --repo "$repo" 2>&1); then
        # Still open although the gate passes: the merge itself failed.
        conflict=""
        [ "$(gh pr view "$pr" -R "$repo" --json mergeable -q .mergeable 2>/dev/null)" != CONFLICTING ] || conflict=": it has conflicts with main"
        gate_lines+="PR #$pr passes the gate but was not merged$conflict."$'\n'
      else gate_lines+="PR #$pr: $(grep -E '^(FAIL|WAIT) ' <<<"$out" | head -10 | tr '\n' ';')"$'\n'; fi
    done
  fi
  if [ -n "$open" ] || [ -n "$gate_lines" ]; then
    why=$'\n'"${gate_lines:-no gate output}"
  elif [ -n "$(prs_json closed | head -1)" ]; then
    why="its pull request was closed without merging."
  else
    why="the run ended without an agent/$number- pull request (implement job: ${RESULT:-unknown})."
  fi
  gh issue comment "$number" -R "$repo" --body "Agent run ${RUN_URL:-}: not merged. Moved to Inbox, it needs the owner: $why Comment here and move the card to Ready for agents to let it run again. @rzvdaniel" >/dev/null || true
  move_card Inbox || true
fi
# Start Agent Keeper's Pick up now (#1953); the 10-minute timer stays as the safety net.
"$board" kick "$repo" "$number" || true
exit "$move_failed"
