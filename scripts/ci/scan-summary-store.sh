#!/usr/bin/env bash
# Shared by the full scan's publish and failure scripts: put one file into the private reports repository, replacing it when it exists (#2360).
# Needs GH, repo and a GH_TOKEN in the environment of the caller.
store_report_file() {
    local path="$1" file="$2" message="$3" sha body
    sha=$("$GH" api "repos/$repo/contents/$path" --jq .sha 2>/dev/null || true)
    body=$(mktemp)
    base64 -w0 "$file" | jq -Rs --arg m "$message" --arg s "$sha" '{message: $m, content: rtrimstr("\n")} + (if $s == "" then {} else {sha: $s} end)' > "$body"
    "$GH" api -X PUT "repos/$repo/contents/$path" --input "$body" --jq .content.html_url
    local rc=$?
    rm -f "$body"
    return $rc
}
