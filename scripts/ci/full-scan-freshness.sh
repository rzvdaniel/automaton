#!/usr/bin/env bash
# File or comment on one issue when no Security full scan has succeeded for MAX_DAYS days, even if no run happened (#2306).
# Environment: REPO, RUN_URL, MAX_DAYS (default 10), NOW (epoch seconds, default now), GH_BIN (default gh), OWNER (optional assignee).
set -euo pipefail
GH=${GH_BIN:-gh}
REPO=${REPO:?REPO is required}
RUN_URL=${RUN_URL:-}
MAX_DAYS=${MAX_DAYS:-10}
NOW=${NOW:-$(date +%s)}
TITLE='The weekly full security scan has not succeeded recently'
last=$("$GH" run list --repo "$REPO" --workflow security-full-scan.yml --status success --limit 1 --json updatedAt --jq '.[0].updatedAt // empty')
if [[ -n "$last" ]]; then
    age=$(( (NOW - $(date -d "$last" +%s)) / 86400 ))
    [[ "$age" -ge "$MAX_DAYS" ]] || { echo "Last successful scan $age days ago"; exit 0; }
    since="the last success was $age days ago ($last)"
else
    since="no run has succeeded"
fi
existing=$("$GH" issue list --repo "$REPO" --state open --search "\"$TITLE\" in:title" --json number,title \
    --jq "[.[] | select(.title == \"$TITLE\")][0].number // empty")
if [[ -n "$existing" ]]; then
    "$GH" issue comment "$existing" --repo "$REPO" --body "Still no successful scan: $since. $RUN_URL" >/dev/null
    echo "Commented on #$existing"
    exit 0
fi
args=(--repo "$REPO" --title "$TITLE")
[[ -z "${OWNER:-}" ]] || args+=(--assignee "$OWNER")
"$GH" issue create "${args[@]}" --body "**Problem**
No \`Security full scan\` has succeeded for $MAX_DAYS days: $since. $RUN_URL

**Expected**
The weekly scan runs and reports.

**Done when**
- A \`Security full scan\` on \`main\` succeeds. Checked by that workflow.

Move this card to Inbox on board 17." >/dev/null
echo "Filed an issue"
