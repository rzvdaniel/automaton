#!/usr/bin/env bash
# File or comment on one issue when the weekly full scan stops before it reports (#2299).
# Environment: STAGE (not-started or not-reported), REPO, RUN_URL, VERSION (optional), GH_BIN (default gh), OWNER (optional assignee).
set -euo pipefail
GH=${GH_BIN:-gh}
REPO=${REPO:?REPO is required}
RUN_URL=${RUN_URL:?RUN_URL is required}
VERSION=${VERSION:-unknown}
case "${STAGE:-not-started}" in
    not-reported) WHAT='scanned but did not report its findings' ;;
    *) WHAT='stopped before it scanned' ;;
esac
TITLE='The weekly full security scan could not run'
existing=$("$GH" issue list --repo "$REPO" --state open --search "\"$TITLE\" in:title" --json number,title \
    --jq "[.[] | select(.title == \"$TITLE\")][0].number // empty")
if [[ -n "$existing" ]]; then
    "$GH" issue comment "$existing" --repo "$REPO" --body "Failed again ($WHAT) for version $VERSION. Run: $RUN_URL" >/dev/null
    echo "Commented on #$existing"
    exit 0
fi
args=(--repo "$REPO" --title "$TITLE")
[[ -z "${OWNER:-}" ]] || args+=(--assignee "$OWNER")
"$GH" issue create "${args[@]}" --body "**Problem**
The weekly \`Security full scan\` $WHAT (version $VERSION). Run: $RUN_URL

**Expected**
The scan runs and reports.

**Done when**
- The next \`Security full scan\` on \`main\` scans and reports. Checked by that workflow.

Move this card to Inbox on board 17."
