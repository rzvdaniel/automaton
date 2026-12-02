#!/usr/bin/env bash
# File or comment on one lesson issue (and place it on board 17 Inbox) when a release candidate install check fails.
# Environment: REPO, COMMIT_SHA, VERSION (optional), RELEASE_RUN_URL, CHECK_RUN_URL (optional),
# FAILED_STEP (optional), ISSUE_TITLE (optional), AGENT_BOARD (default rzvdaniel/17),
# BOARD_SCRIPT (default .agents/tools/agent-board.sh),
# AGENT_GH_TOKEN (optional, needed for board 17), GITHUB_TOKEN (fallback for repo issues).
set -euo pipefail

GH=${GH_BIN:-gh}
REPO=${REPO:?REPO is required}
COMMIT_SHA=${COMMIT_SHA:?COMMIT_SHA is required}
VERSION=${VERSION:-unknown}
RELEASE_RUN_URL=${RELEASE_RUN_URL:?RELEASE_RUN_URL is required}
CHECK_RUN_URL=${CHECK_RUN_URL:-unavailable}
FAILED_STEP=${FAILED_STEP:-unknown}
ISSUE_TITLE=${ISSUE_TITLE:-Release candidate install check failed}
ISSUE_LABEL=${ISSUE_LABEL:-lesson}  # nightly-check for the nightly full run (#2090); created when missing
if [[ "$ISSUE_LABEL" == nightly-check ]]; then
    WHAT="The nightly full install check (depth full, mode all)"; NOTE="The newest release stays published."
    STEPS='`Release install check` ran on schedule with `depth: full` (smoke path, ZAP scans, destructive checks, backup/restore) against the newest release on a throwaway Hetzner server.'
    EXPECTED='The nightly `Release install check` (`depth: full`, `mode=all`) passes.'
    DONE='The root cause is fixed and the next nightly run passes.'
else
    STEPS='1. `Publish Automaton Server` built candidate images and `candidate-bundle` from `'"$COMMIT_SHA"'`.
2. `Release install check` (`mode=all`) ran upgrade, fresh install, scans, Studio smoke check, and backup/restore on a throwaway Hetzner server.'
    EXPECTED='The candidate `Release install check` (`mode=all`) passes before the release is published.'
    DONE='The root cause is fixed and a release candidate passes `Release install check` (`mode=all`).'
    WHAT='The release candidate install check (`mode=all`)'; NOTE="No release tags or GitHub release were published."
fi
BOARD=${AGENT_BOARD:-rzvdaniel/17}
BOARD_SCRIPT=${BOARD_SCRIPT:-.agents/tools/agent-board.sh}
BOARD_OWNER=${BOARD%%/*}
BOARD_NUM=${BOARD##*/}

ISSUE_TOKEN=${AGENT_GH_TOKEN:-${GITHUB_TOKEN:-${GH_TOKEN:-}}}
BOARD_TOKEN=${AGENT_GH_TOKEN:-${GH_TOKEN:-}}

run_gh_issue() {
    if [[ -n "$ISSUE_TOKEN" ]]; then
        if GH_TOKEN="$ISSUE_TOKEN" "$GH" "$@"; then
            return 0
        fi
        if [[ -n "${GITHUB_TOKEN:-}" && "$ISSUE_TOKEN" != "$GITHUB_TOKEN" ]]; then
            GH_TOKEN="$GITHUB_TOKEN" "$GH" "$@"
            return $?
        fi
        return 1
    fi
    "$GH" "$@"
}

ensure_board_inbox() {
    local issue_num=$1 issue_url=$2
    if [[ -z "$BOARD_TOKEN" ]]; then
        echo "::warning::AGENT_GH_TOKEN is not set; move #$issue_num to Inbox on board $BOARD." >&2
        return 0
    fi
    if ! GH_TOKEN="$BOARD_TOKEN" "$GH" project item-add "$BOARD_NUM" --owner "$BOARD_OWNER" --url "$issue_url" >/dev/null 2>&1; then
        echo "::warning::Could not add #$issue_num to board $BOARD; move it to Inbox by hand." >&2
        return 0
    fi
    local attempt moved=false
    for attempt in 1 2 3; do
        if AGENT_GH="$GH" AGENT_BOARD="$BOARD" GH_TOKEN="$BOARD_TOKEN" bash "$BOARD_SCRIPT" move "$REPO" "$issue_num" Inbox 2>/dev/null; then
            moved=true
            break
        fi
        sleep 2
    done
    if ! $moved; then
        echo "::warning::Added #$issue_num to board $BOARD, but could not move it to Inbox." >&2
    fi
}

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

existing_json=$(run_gh_issue issue list --repo "$REPO" --state open --label "$ISSUE_LABEL" --limit 200 --json number,title,url,labels,author)
existing_row=$(EXISTING_JSON="$existing_json" python3 - "$ISSUE_TITLE" <<'PY'
import json, os, sys
TRUSTED = {"rzvdaniel", "rzvdaniel-bot", "github-actions[bot]", "app/github-actions"}
target = sys.argv[1]
for item in json.loads(os.environ["EXISTING_JSON"]):
    author = (item.get("author") or {}).get("login", "")
    if item.get("title") == target and author in TRUSTED:
        labels = ",".join(lbl.get("name", "") for lbl in item.get("labels", []))
        print(f"{item['number']}\t{item['url']}\t{labels}")
        break
PY
)

if [[ -n "$existing_row" ]]; then
    IFS=$'\t' read -r issue_num issue_url issue_labels <<< "$existing_row"
    if [[ ",$issue_labels," != *",$ISSUE_LABEL,"* ]]; then
        run_gh_issue issue edit "$issue_num" --repo "$REPO" --add-label "$ISSUE_LABEL" >/dev/null || true
    fi
    cat > "$work/comment.md" <<EOF
${WHAT^} failed again. $NOTE

- **Version:** \`$VERSION\`
- **Commit:** \`$COMMIT_SHA\`
- **Failed step:** $FAILED_STEP
- **Release run:** $RELEASE_RUN_URL
- **Install check run:** $CHECK_RUN_URL
EOF
    run_gh_issue issue comment "$issue_num" --repo "$REPO" --body-file "$work/comment.md" >/dev/null
    if [[ -n "$BOARD_TOKEN" ]]; then
        on_board=$(GH_TOKEN="$BOARD_TOKEN" "$GH" project item-list "$BOARD_NUM" --owner "$BOARD_OWNER" --format json -L 200 \
            --jq "[.items[] | select(.content.type == \"Issue\" and .content.repository == \"$REPO\" and .content.number == $issue_num)] | length" 2>/dev/null || echo 1)
        if [[ "$on_board" == 0 ]]; then
            ensure_board_inbox "$issue_num" "$issue_url"
        fi
    fi
    echo "Commented on existing lesson issue #$issue_num ($issue_url)"
    exit 0
fi

short_sha=${COMMIT_SHA:0:12}
cat > "$work/body.md" <<EOF
**Problem**
$WHAT failed for \`$VERSION\` at commit \`$short_sha\`. $NOTE

**Steps**
$STEPS

**Result**
Failed at: \`$FAILED_STEP\`.
- Release run: $RELEASE_RUN_URL
- Install check run: $CHECK_RUN_URL

**Expected**
$EXPECTED

**Done when**
$DONE
EOF

[[ "$ISSUE_LABEL" == lesson ]] || run_gh_issue label create "$ISSUE_LABEL" --repo "$REPO" --description "Failed nightly full install check" --color D93F0B >/dev/null 2>&1 || true
issue_url=$(run_gh_issue issue create --repo "$REPO" --label "$ISSUE_LABEL" --title "$ISSUE_TITLE" --body-file "$work/body.md")
issue_num=${issue_url##*/}
ensure_board_inbox "$issue_num" "$issue_url"
echo "Filed lesson issue #$issue_num ($issue_url)"
