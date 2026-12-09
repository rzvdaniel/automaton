#!/usr/bin/env bash
# Stores the full scan's report files and summary.json (also as scans/latest.json) in the private reports repository and opens one summary issue there (#2346). The report lists
# weaknesses before they are fixed, so it never goes to a public artifact, log or issue. Prints only the issue URL.
#   publish-full-scan-report.sh DIR VERSION PROOF_FILE
# Environment: REPORTS_REPO (private repository), AGENT_GH_TOKEN (write access there), RUN_URL, GH_BIN (default gh), NOW_DATE (optional).
set -euo pipefail
dir="${1:?Usage: publish-full-scan-report.sh DIR VERSION PROOF_FILE}"; version="${2:?}"; proof="${3:?}"
GH=${GH_BIN:-gh}; repo="${REPORTS_REPO:?REPORTS_REPO is required}"; token="${AGENT_GH_TOKEN:?AGENT_GH_TOKEN is required}"
date_utc="${NOW_DATE:-$(date -u +%F)}"
export GH_TOKEN="$token"
. "$(dirname "${BASH_SOURCE[0]}")/scan-summary-store.sh"
target="scans/$date_utc-$version"
if "$GH" api "repos/$repo/contents/$target/full.json" >/dev/null 2>&1; then target="$target-${GITHUB_RUN_ID:-$$}"; fi
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
links=""
for f in full.json full.html zap.log; do
    [[ -s "$dir/$f" ]] || continue
    base64 -w0 "$dir/$f" > "$tmp/b64"
    jq -n --arg m "Full scan $date_utc $version: $f" --rawfile c "$tmp/b64" '{message: $m, content: ($c | rtrimstr("\n"))}' > "$tmp/body.json"
    url=$("$GH" api -X PUT "repos/$repo/contents/$target/$f" --input "$tmp/body.json" --jq .content.html_url) \
        || { echo "::error::Could not store $f in the private reports repository"; exit 1; }
    links+="- [$f]($url)"$'\n'
done
if [[ -s "$dir/summary.json" ]]; then
    jq --arg f "$target" '.report_folder = $f' "$dir/summary.json" > "$tmp/summary.json"
    for dest in "$target/summary.json" scans/latest.json; do
        url=$(store_report_file "$dest" "$tmp/summary.json" "Full scan $date_utc $version: summary") \
            || { echo "::error::Could not store the summary in the private reports repository"; exit 1; }
    done
    links+="- [summary.json]($url)"$'\n'
fi
[[ -n "$links" ]] || { echo "::error::No report file to store"; exit 1; }
body="Weekly full security scan of version $version. Run: ${RUN_URL:-unknown}

$(cat "$proof")

Files:
$links"
"$GH" issue create --repo "$repo" --title "Scan $date_utc" --body "$body" \
    || { echo "::error::Could not open the summary issue in the private reports repository"; exit 1; }
