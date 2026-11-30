#!/usr/bin/env bash
# Board helper for agent workflows (board AGENT_BOARD, default rzvdaniel/17). Uses the runner's `gh` login.
#   agent-board.sh move <owner/repo> <number> <Status>   move the card
#   agent-board.sh kick [<owner/repo> <number>]          start Agent Keeper's Pick up now (#1953); comments on the issue if it fails
#   agent-board.sh pick                                  start agent-issue.yml for the top Ready card with a Done when and move it to Running
# pick does nothing while another agent-issue.yml run is in flight, and sends cards without "Done when" back to
# Inbox with one comment. Flow state lives in the board Status only, never in labels.
set -euo pipefail
GH=${AGENT_GH:-gh}
BOARD=${AGENT_BOARD:-rzvdaniel/17}
# Repositories whose Ready cards are picked. The runner and agent-issue.yml live in automaton; every repo is started
# with a workflow_dispatch of agent-issue.yml there.
REPOS=${AGENT_REPOS:-automaton automaton-apps automaton-monster}
OWNER=${BOARD%%/*}; NUM=${BOARD##*/}

items() { "$GH" project item-list "$NUM" --owner "$OWNER" --format json -L 200 \
  --jq '.items[]|select(.content.type=="Issue")|[.id,.content.repository,.content.number,.status]|@tsv'; }

# Start Agent Keeper's Pick up Action through the Automaton API so the next card starts now, not at the next 10-minute
# timer tick (the timer stays as the safety net). Needs AGENT_PICKUP_URL, AGENT_PICKUP_APP_ID and AGENT_PICKUP_KEY
# (repo variables and secret); without them it does nothing. SkipIfRunning in the Action prevents two passes at once.
# Never fails the caller: after the retries it comments on the issue (when given) and returns 0.
kick() { # [repo number]
  # The key goes into a curl config line: it must not contain " or \ (Automaton-generated keys do not).
  [[ -n ${AGENT_PICKUP_URL:-} && -n ${AGENT_PICKUP_APP_ID:-} && -n ${AGENT_PICKUP_KEY:-} ]] || { echo "pickup not configured; the timer starts the next card" >&2; return 0; }
  local n=${AGENT_PICKUP_TRIES:-3} i code body='{"input":{}}'
  # The Action API requires an "input" object; ignore_run lets Pick up skip the run that is finishing.
  [[ -n ${GITHUB_RUN_ID:-} ]] && body="{\"input\":{\"ignore_run\":\"$GITHUB_RUN_ID\"}}"
  for ((i=1; i<=n; i++)); do
    code=$(printf 'header = "X-API-Key: %s"\n' "$AGENT_PICKUP_KEY" | "${AGENT_CURL:-curl}" -s -o /dev/null -w '%{http_code}' -m 60 -K - \
      -X POST -H 'Content-Type: application/json' -d "$body" \
      "${AGENT_PICKUP_URL%/}/api/apps/$AGENT_PICKUP_APP_ID/actions/pick/executions" 2>/dev/null) || code=000
    [[ $code == 2* ]] && { echo "pick up started"; return 0; }
    (( i < n )) && sleep "${AGENT_PICKUP_DELAY:-5}"
  done
  echo "could not start Pick up (HTTP $code)" >&2
  if [[ -n ${1:-} && -n ${2:-} ]]; then
    "$GH" issue comment "$2" -R "$1" --body "Could not start Agent Keeper's Pick up after $n tries (HTTP $code); the 10-minute timer will start the next card." >/dev/null || true
  fi
  return 0
}

move() { # repo number status
  local id pid f
  # Read the whole list: an early awk exit would SIGPIPE gh and fail the pipeline under pipefail (#1941).
  id=$(items | awk -F'\t' -v r="$1" -v n="$2" '!f && $2==r && $3==n {print $1; f=1}'); [[ -n $id ]] || { echo "card $1#$2 not on board" >&2; return 1; }
  pid=$("$GH" project view "$NUM" --owner "$OWNER" --format json --jq .id)
  f=$("$GH" project field-list "$NUM" --owner "$OWNER" --format json \
    --jq ".fields[]|select(.name==\"Status\")|[.id,(.options[]|select(.name==\"$3\")|.id)]|@tsv")
  [[ $f == *$'\t'* ]] || { echo "no status $3" >&2; return 1; }
  "$GH" project item-edit --id "$id" --project-id "$pid" --field-id "${f%%$'\t'*}" --single-select-option-id "${f#*$'\t'}" >/dev/null
  [[ $3 == "Ready for agents" ]] && kick "$1" "$2"
  return 0
}

pick() {
  local id repo num st done_ busy
  # The lock against two runs is an in-flight agent-issue.yml run; no label is involved. The calling run
  # (GITHUB_RUN_ID, set when the finish job kicks) is ignored: it is ending and must not block the next card.
  for busy in in_progress queued waiting pending requested; do
    [[ -n $("$GH" run list -R "$OWNER/automaton" -w agent-issue.yml -s "$busy" --json databaseId \
      --jq "[.[].databaseId|select(tostring != \"${GITHUB_RUN_ID:-}\")]|.[]") ]] \
      && { echo "an agent-issue.yml run is $busy; nothing to pick"; return 0; }
  done
  while IFS=$'\t' read -r id repo num st; do
    [[ $st == "Ready for agents" && " $REPOS " == *" ${repo#*/} "* ]] || continue
    done_=$("$GH" issue view "$num" -R "$repo" --json body --jq '.body|(test("(^|\\n)\\W*Done when";"i")) and ((test("(^|\\n)\\W*Before work[^\\n]*\\n+([^\\n#*]*\\n)*[ \\t]*[-*] \\[ \\]";"i"))|not)') || continue
    if [[ $done_ != true ]]; then
      "$GH" issue comment "$num" -R "$repo" --body "Moved back to Inbox: the issue has no Done when section or an unticked Before work box. Fix that, then move the card to Ready for agents." >/dev/null || true
      move "$repo" "$num" Inbox || true; continue
    fi
    # agent-issue.yml runs in automaton for every repository; the runner's login is the allowlisted actor.
    "$GH" workflow run agent-issue.yml -R "$OWNER/automaton" -f repo="$repo" -f number="$num" >/dev/null \
      || { echo "could not start $repo#$num" >&2; return 1; }
    move "$repo" "$num" Running || true
    echo "picked $repo#$num"; return 0
  done < <(items)
  echo "no Ready card"
}

case ${1:-} in
  move) move "${2:?repo}" "${3:?number}" "${4:?status}" ;;
  pick) pick ;;
  kick) kick "${2:-}" "${3:-}" ;;
  *) echo "usage: agent-board.sh move <owner/repo> <number> <Status> | pick | kick [<owner/repo> <number>]" >&2; exit 2 ;;
esac
