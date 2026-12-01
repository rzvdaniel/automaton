#!/usr/bin/env bash
# Waits until no earlier run of the CI-server workflows is still active, so runs use the shared Hetzner project and
# Cloudflare zone one at a time, in the order they were started (run ids grow). A GitHub concurrency group keeps only
# one waiting run and cancels the rest (#1896); this lock never cancels anything.
# Needs GH_TOKEN, GH_REPO and RUN_ID; MAX_WAIT_SECONDS (default 7200) and POLL_SECONDS (default 60) are optional.
set -euo pipefail
: "${GH_REPO:?}" "${RUN_ID:?}"
max_wait=${MAX_WAIT_SECONDS:-7200}
poll=${POLL_SECONDS:-60}
workflows=(release-install-check.yml security-full-scan.yml restore-drill.yml)

# Prints the ids of runs that hold or are ahead in the turn, one per line: earlier runs that are still active, and
# newer runs that are active and already past their wait step (a re-run of an older run must not start beside them, #2008).
earlier_active() {
    local wf status id
    for wf in "${workflows[@]}"; do
        for status in queued in_progress waiting pending requested; do
            gh api "repos/$GH_REPO/actions/workflows/$wf/runs?status=$status&per_page=100" |
                jq -r ".workflow_runs[] | select(.id != $RUN_ID) | .id"
        done
    done | sort -u | while read -r id; do
        if (( id < RUN_ID )) || past_wait "$id"; then echo "$id"; fi
    done
}

# True when a job of the run has finished its "Wait for earlier ..." step.
past_wait() {
    local jobs
    jobs=$(gh api "repos/$GH_REPO/actions/runs/$1/jobs?per_page=100") || return 0 # unreadable: assume it holds the turn
    jq -e '[.jobs[].steps[]? | select((.name | startswith("Wait for earlier")) and .status == "completed")] | length > 0' <<< "$jobs" >/dev/null
}

start=$SECONDS
while true; do
    ids=$(earlier_active)
    if [[ -z "$ids" ]]; then
        echo "No earlier CI server run is active; starting after $((SECONDS - start))s."
        exit 0
    fi
    if (( SECONDS - start >= max_wait )); then
        echo "::error::Waited $((max_wait / 60)) minutes for earlier CI server runs to finish ($(tr '\n' ' ' <<< "$ids")). Re-dispatch the check once they are done."
        exit 1
    fi
    echo "Waiting for earlier run(s): $(tr '\n' ' ' <<< "$ids")"
    sleep "$poll"
done
