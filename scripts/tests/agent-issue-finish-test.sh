#!/usr/bin/env bash
# Test .agents/tools/agent-issue-finish.sh with fake gh, merge-gate, agent-run and board:
# merged PR -> Done; failing gate -> Inbox with the failing gate lines in the comment; no PR -> Inbox; review-only gap starts reviewers;
# an in-flight agent-pr-review.yml run is waited for instead (#2069).
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
mkdir "$t/bin" "$t/tools"
cp "$root/.agents/tools/agent-issue-finish.sh" "$t/tools/"
cat > "$t/bin/gh" <<'SH'
#!/bin/sh
case "$1 $2" in
  "pr list")
    case "$*" in
      *"--state open"*) echo "$FAKE_OPEN" ;;
      *"--state merged"*) echo "$FAKE_MERGED" ;;
      *) echo "$FAKE_CLOSED" ;;
    esac ;;
  "issue comment") echo "$*" >> "$FAKE_DIR/comments" ;;
  "run list") echo "${FAKE_REVIEW_RUN:-}" ;;
  "run watch") echo "$*" >> "$FAKE_DIR/watched" ;;
esac
exit 0
SH
chmod +x "$t/bin/gh"; printf '#!/bin/sh\nshift\nexec "$@"\n' > "$t/bin/timeout"; chmod +x "$t/bin/timeout"
cat > "$t/tools/merge-gate.py" <<'PY'
import os, sys
pr = sys.argv[1]; d = os.environ["FAKE_DIR"]
if "--merge" in sys.argv and pr in os.environ.get("GATE_OK", "").split():
    open(d + "/merged", "a").write(pr + "\n"); sys.exit(0)
if pr == "12":
    print("PASS  ci: green\nFAIL  review: none\nFAIL  security: none\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "13":
    print("FAIL  ci: not green: unit-tests\nMERGE GATE: FAIL"); sys.exit(1)
sys.exit(0 if pr in os.environ.get("GATE_OK", "").split() else 1)
PY
printf '#!/bin/sh\necho "$PR_URL" >> "$FAKE_DIR/started"\n' > "$t/tools/agent-run.sh"
printf '#!/bin/sh\necho "$*" >> "$FAKE_DIR/board"\n' > "$t/tools/board.sh"
chmod +x "$t/tools/agent-run.sh" "$t/tools/board.sh"
run() { # resets state, runs with the given env
  rm -f "$t/comments" "$t/board" "$t/started" "$t/merged" "$t/watched"
  env PATH="$t/bin:$PATH" FAKE_DIR="$t" AGENT_BOARD_TOOL="$t/tools/board.sh" AGENT_REPO=o/r NUMBER=5 "$@" \
    bash "$t/tools/agent-issue-finish.sh" >/dev/null
}
fail() { echo "FAIL $1"; exit 1; }

# 1. A PR that passes the gate is merged and the card goes to Done.
run FAKE_OPEN=11 GATE_OK=11 FAKE_MERGED=11 FAKE_CLOSED=
grep -q '^move o/r 5 Done' "$t/board" || fail "1: card not Done"
[ ! -f "$t/comments" ] || fail "1: unexpected comment"

# 2. A PR that fails on CI is not merged: card to Inbox, comment names the failing gate line, no reviewers.
run FAKE_OPEN=13 FAKE_MERGED= FAKE_CLOSED=
grep -q '^move o/r 5 Inbox' "$t/board" || fail "2: card not Inbox"
grep -q 'FAIL  ci: not green: unit-tests' "$t/comments" || fail "2: comment lacks the failing gate line"
[ ! -f "$t/started" ] || fail "2: reviewers started for a CI failure"

# 3. A review-only gap starts the reviewers; if the gate still fails the card goes to Inbox.
run FAKE_OPEN=12 FAKE_MERGED= FAKE_CLOSED=
[ "$(cat "$t/started")" = "https://github.com/o/r/pull/12" ] || fail "3: reviewers not started"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "3: card not Inbox"
grep -q 'FAIL  review: none' "$t/comments" || fail "3: comment lacks review line"

# 4. No PR at all: Inbox with a reason. A PR closed unmerged: Inbox too.
run FAKE_OPEN= FAKE_MERGED= FAKE_CLOSED=
grep -q 'without an agent/5- pull request' "$t/comments" || fail "4: reason"
run FAKE_OPEN= FAKE_MERGED= FAKE_CLOSED=9
grep -q 'closed without merging' "$t/comments" || fail "4: closed reason"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "4: card not Inbox"

# 5. An in-flight agent-pr-review.yml run is waited for, not duplicated: no reviewers start.
run FAKE_OPEN=12 FAKE_MERGED= FAKE_CLOSED= FAKE_REVIEW_RUN=777
[ ! -f "$t/started" ] || fail "5: reviewers started despite the in-flight review run"
grep -q 'run watch 777' "$t/watched" || fail "5: review run not watched"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "5: card not Inbox"

# 6. Without an in-flight run, a tool without subagents starts one fresh run per missing piece.
run FAKE_OPEN=12 FAKE_MERGED= FAKE_CLOSED= FAKE_REVIEW_RUN= AGENT_REVIEW_CLI=muse
[ "$(wc -l < "$t/started")" = 2 ] || fail "6: one run per missing piece not started"
[ ! -f "$t/watched" ] || fail "6: unexpected watch"
echo PASS
