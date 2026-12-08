#!/usr/bin/env bash
# Warns when a passing install check is much slower than the median of earlier passing runs. Never fails.
#   compare-install-check-timing.sh CURRENT.json PREVIOUS_DIR
# Environment: MIN_RUNS (5), MAX_RUNS (10), THRESHOLD_PERCENT (30), REPORT=1 files or comments on one issue, GH_BIN, REPO, RUN_URL.
set -uo pipefail

current=${1:-}
previous_dir=${2:-}
GH=${GH_BIN:-gh}
min_runs=${MIN_RUNS:-5}
max_runs=${MAX_RUNS:-10}
threshold=${THRESHOLD_PERCENT:-30}
label=install-check-slow

summary() { if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then printf '%s\n' "$*" >> "$GITHUB_STEP_SUMMARY"; fi; }

compare() {
    [[ -s "$current" ]] || { echo "No timing file for this run: nothing to compare."; return 0; }
    [[ -d "$previous_dir" ]] || { echo "No earlier timing files: nothing to compare."; return 0; }
    mapfile -t files < <(find "$previous_dir" -name '*.json' -type f | sort -r | head -n "$max_runs")
    local valid=()
    local f
    for f in "${files[@]}"; do jq -e '.total | numbers' "$f" > /dev/null 2>&1 && valid+=("$f"); done
    if (( ${#valid[@]} < min_runs )); then
        echo "Only ${#valid[@]} earlier results (need $min_runs): no timing comparison yet."
        summary "- Timing: only ${#valid[@]} earlier results (need $min_runs), no comparison yet"
        return 0
    fi
    local result
    result=$(jq -rn --slurpfile cur "$current" --argjson t "$threshold" '
        def median: sort | if length == 0 then 0 elif length % 2 == 1 then .[length / 2 | floor] else (.[length / 2 - 1] + .[length / 2]) / 2 end;
        [inputs] as $prev
        | ($prev | map(.total) | median) as $med
        | $cur[0] as $c
        | ($prev | map(.steps // []) | add // [] | group_by(.name) | map({key: .[0].name, value: (map(.seconds) | median)}) | from_entries) as $stepMed
        | [$c.steps[] | {name, grew: (.seconds - ($stepMed[.name] // .seconds)), seconds}] | sort_by(-.grew) | map(select(.grew > 0)) | .[:3] as $top
        | {median: $med, total: $c.total, slow: ($c.total > $med * (100 + $t) / 100), top: $top}
        | "\(.slow)\t\(.total)\t\(.median)\t\(.top | map("\(.name) (+\(.grew)s)") | join(", "))"' "${valid[@]}") || { echo "Could not compare timings."; return 0; }
    local slow total median steps
    IFS=$'\t' read -r slow total median steps <<< "$result"
    if [[ "$slow" != true ]]; then
        echo "Install check took ${total}s, median of the last ${#valid[@]} runs is ${median}s: within range."
        return 0
    fi
    local msg="Install check took ${total}s, more than ${threshold}% above the median ${median}s of the last ${#valid[@]} passing runs. Steps that grew most: ${steps:-none}."
    echo "::warning::$msg"
    summary "- Timing warning: $msg"
    [[ "${REPORT:-}" == 1 ]] && report "$msg"
    return 0
}

report() {
    local body="$1${RUN_URL:+ Run: $RUN_URL}" number
    number=$("$GH" issue list --repo "${REPO:-}" --label "$label" --state open --json number --jq '.[0].number // empty' 2>/dev/null)
    if [[ -n "$number" ]]; then
        "$GH" issue comment "$number" --repo "${REPO:-}" --body "$body" > /dev/null 2>&1 || echo "::warning::Could not comment on #$number."
    else
        "$GH" label create "$label" --repo "${REPO:-}" --color FBCA04 > /dev/null 2>&1
        "$GH" issue create --repo "${REPO:-}" --label "$label" --title 'Install check is much slower than usual' --body "$body" > /dev/null 2>&1 || echo "::warning::Could not file the issue."
    fi
}

compare || true
exit 0
