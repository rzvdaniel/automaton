#!/usr/bin/env bash
# One issue per new high finding in the private reports repository (#2368); a finding known there (open or closed) is not filed again.
# Environment: FAILING_JSON, REPORTS_REPO, AGENT_GH_TOKEN, RUN_URL, VERSION, OWNER, GH_BIN (default gh).
set -uo pipefail
GH=${GH_BIN:-gh}; repo="${REPORTS_REPO:?REPORTS_REPO is required}"
[[ -s "${FAILING_JSON:?FAILING_JSON is required}" ]] || exit 0
export GH_TOKEN="${AGENT_GH_TOKEN:?AGENT_GH_TOKEN is required}"
jq -c '.[]' "$FAILING_JSON" | while read -r f; do
  title="Full scan finding: $(jq -r '"\(.title) on \(.where)"' <<< "$f")"
  title="${title:0:200}"
  known=$("$GH" issue list -R "$repo" --state all --search "\"$title\" in:title" --json number,title --jq '.[] | "\(.number)\t\(.title)"' | awk -F'\t' -v t="$title" '$2 == t {print $1; exit}')
  if [[ -n "$known" ]]; then
    echo "Known: $title"
    # Record this run on the known finding so the daily report can tie the failed run to it (#2421).
    "$GH" issue comment "$known" -R "$repo" --body "Found again by the weekly full scan (version ${VERSION:-unknown}). Run: ${RUN_URL:-}" || true
    continue
  fi
  "$GH" issue create -R "$repo" --title "$title" --assignee "${OWNER:-}" \
    --body "The weekly signed-in full scan (version ${VERSION:-unknown}) found: $(jq -r '"\(.level) \(.title), rule \(.id), at \(.where)"' <<< "$f"). Run: ${RUN_URL:-}. If this is a real finding, write a separate public issue without the exploit details after the fix is planned." || true
done
