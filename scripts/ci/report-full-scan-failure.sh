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
if [[ -n "${REPORTS_REPO:-}" && -n "${AGENT_GH_TOKEN:-}" ]]; then
    repo="$REPORTS_REPO"; date_utc="${NOW_DATE:-$(date -u +%F)}"; run_id="${GITHUB_RUN_ID:-$$}"
    . "$(dirname "${BASH_SOURCE[0]}")/scan-summary-store.sh"
    tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
    latest_run=$(GH_TOKEN="$AGENT_GH_TOKEN" "$GH" api "repos/$repo/contents/scans/latest.json" --jq .content 2>/dev/null | base64 -d 2>/dev/null | jq -r '.run_id // empty' 2>/dev/null || true)
    if [[ "$latest_run" != "$run_id" ]]; then
        jq -n --arg d "$(date -u +%FT%TZ)" --arg id "$run_id" --arg url "$RUN_URL" --arg v "$VERSION" --arg stage "${STAGE:-not-started}" --arg w "$WHAT" \
            '{schema_version: 1, date: $d, run_id: $id, run_url: $url, server_version: $v, result: "did_not_run", reason: $w, stage: $stage, report_folder: null}' > "$tmp/summary.json"
        folder="scans/$date_utc-$VERSION-did-not-run-$run_id"
        export GH_TOKEN="$AGENT_GH_TOKEN"
        for dest in "$folder/summary.json" scans/latest.json; do
            store_report_file "$dest" "$tmp/summary.json" "Full scan $date_utc $VERSION: did not run" >/dev/null || echo "::warning::Could not store the did-not-run summary"
        done
        unset GH_TOKEN
    fi
fi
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
