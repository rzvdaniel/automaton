#!/usr/bin/env bash
# Test .agents/tools/agent-issue-finish.sh with fake gh, merge-gate, agent-run and board:
# merged PR -> Done; failing gate -> Inbox with the failing gate lines in the comment; no PR -> Inbox; review-only gap starts reviewers;
# a failing non-review row gets one fix run first; still failing after two fix rounds -> Inbox.
set -euo pipefail
# The caller's agent settings must not leak into the script under test.
for v in $(compgen -e AGENT_) STEP NUMBER RUN_URL RESULT REVIEW_RESULT_FILE; do unset "$v"; done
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
  "run list") if [ -n "${FAKE_CHECK_AFTER_FIX:-}" ] && ls "$FAKE_DIR"/fixed* >/dev/null 2>&1; then echo "$FAKE_CHECK_AFTER_FIX"; else echo "${FAKE_CHECK:-none}"; fi ;;
  "pr comment") echo "$*" >> "$FAKE_DIR/prcomments" ;;
  "pr view") case "$*" in *"json body"*) echo "${FAKE_BODY-Closes #5}"; exit 0 ;; esac
    case "$*" in *mergeable*) echo "${FAKE_MERGEABLE:-MERGEABLE}"; exit 0 ;; esac
    case "$*" in *comments*) cat "$FAKE_DIR/prcomments" 2>/dev/null; exit 0 ;; esac
    if [ -e "$FAKE_DIR/fixed51" ]; then echo bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb; else echo aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa; fi ;;
  "issue comment") echo "$*" >> "$FAKE_DIR/comments" ;;
  "issue view") echo "${FAKE_ISSUE_STATE:-OPEN}" ;;
esac
exit 0
SH
chmod +x "$t/bin/gh"; printf '#!/bin/sh\nsleep 0.5\necho ci-done >> "$FAKE_DIR/events"\nexit 0\n' > "$t/bin/timeout"; chmod +x "$t/bin/timeout"
cat > "$t/tools/merge-gate.py" <<'PY'
import os, sys
pr = sys.argv[1]; d = os.environ["FAKE_DIR"]
has = lambda n: os.path.exists(f"{d}/{n}")
if "--merge" in sys.argv and os.environ.get("FAKE_MERGE_FAIL"):
    sys.exit(1)
if pr in ("51", "52") and "--record" not in sys.argv:  # red CI and a changes review until the fix round; 52 stays red
    ok = has(f"fixed{pr}") and pr == "51" and has("rmain51") and has("rsec51")
    if "--merge" in sys.argv and ok:
        open(d + "/merged", "a").write(pr + "\n"); sys.exit(0)
    if not ok:
        if not has(f"fixed{pr}") or pr == "52": print("FAIL  ci: not green: unit-tests")
        if not has(f"rmain{pr}"): print("WAIT  review: none")
        if not has(f"rsec{pr}"): print("WAIT  security: none")
        print("MERGE GATE: FAIL"); sys.exit(1)
    sys.exit(0)
if "--record" in sys.argv:  # --record <kind> --result <file> --commit <sha>: PR 41 is always malformed, PR 42 only on the first try, PR 43 cannot be posted
    kind = sys.argv[sys.argv.index("--record") + 1]
    open(d + "/records", "a").write(f"{pr} {kind} {sys.argv[sys.argv.index('--commit') + 1][:4]}\n")
    tries = sum(1 for l in open(d + "/records") if l.split()[:2] == [pr, kind])
    if pr == "41" or (pr == "42" and tries == 1):
        sys.exit(3)
    if pr == "43":
        sys.exit(1)
    if pr == "51" and kind == "main" and not has("fixed51"): sys.exit(0)  # a changes review is recorded but does not pass the gate
    open(d + f"/{'rmain' if kind == 'main' else 'rsec'}{pr}", "w").close(); sys.exit(0)
if "--merge" in sys.argv and (pr in os.environ.get("GATE_OK", "").split() or (pr in ("21", "23", "41", "42") and has(f"rmain{pr}") and has(f"rsec{pr}"))):
    open(d + "/merged", "a").write(pr + "\n"); sys.exit(0)
if pr == "12":
    print("PASS  ci: green\nWAIT  review: none\nWAIT  security: none\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "31":  # held and missing reviews: no fix round, reviews run, never merged
    print("PASS  ci: green\nFAIL  hold: on hold: #5: waiting for the owner\nWAIT  review: none\nWAIT  security: none\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "32":  # conflicts with main: no fix round, never merged, the row reaches the comment
    print("PASS  ci: green\nFAIL  mergeable: the pull request conflicts with main (GitHub reports CONFLICTING)\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "13":  # CI stays red whatever the fix round does
    print("FAIL  ci: not green: unit-tests\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "21" and not has("fixed21"):  # red CI until the fix round ran, then only the reviews are missing
    print("FAIL  ci: not green: unit-tests\nWAIT  review: none\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "61" and not has("rmain61"):  # a low-tier PR: only the main review row, no security row (#2636)
    print("PASS  ci: green\nWAIT  review: no review/main record by rzvdaniel-warden on aaaaaaaa\nMERGE GATE: WAITING FOR REVIEW"); sys.exit(4)
if pr == "61" and "--merge" in sys.argv:
    open(d + "/merged", "a").write(pr + "\n"); sys.exit(0)
if pr == "44" and not has("rsec44"):  # the security row appears only once the main review raised the tier
    print("WAIT  security: none" if has("rmain44") else "WAIT  review: none"); sys.exit(1)
if pr == "44" and "--merge" in sys.argv:
    open(d + "/merged", "a").write(pr + "\n"); sys.exit(0)
if pr in ("21", "23", "41", "42", "43") and not (has(f"rmain{pr}") and has(f"rsec{pr}")):
    print("PASS  ci: green" + ("" if has(f"rmain{pr}") else "\nWAIT  review: none") + ("" if has(f"rsec{pr}") else "\nWAIT  security: none") + "\nMERGE GATE: FAIL"); sys.exit(1)
sys.exit(0 if pr in ("21", "23") or pr in os.environ.get("GATE_OK", "").split() else 1)
PY
cat > "$t/tools/agent-run.sh" <<'SH'
#!/bin/sh
n=${PR_URL##*/}
echo "$(basename "$PROMPT_FILE") $AGENT_CLI $AGENT_MODEL $n" >> "$FAKE_DIR/started"
echo "$(basename "$PROMPT_FILE") ${AGENT_FALLBACK_MODEL:-}" >> "$FAKE_DIR/fallbacks"
case "$PROMPT_FILE" in
  *fix-pr.md) touch "$FAKE_DIR/fixed$n"; cp "$FIX_FINDINGS_FILE" "$FAKE_DIR/fixfile$n" ;;
esac
echo "start $(basename "$PROMPT_FILE")" >> "$FAKE_DIR/events"
case "$PROMPT_FILE" in *review-*) sleep 1 ;; esac
case "$n$PROMPT_FILE" in
  51*review-main.md) if [ -e "$FAKE_DIR/fixed51" ]; then echo "prev=${REVIEW_PREVIOUS_FINDINGS:+$(cat "$REVIEW_PREVIOUS_FINDINGS")} commit=$REVIEW_PREVIOUS_COMMIT head=$REVIEW_COMMIT" > "$FAKE_DIR/prev51"
      else echo '{"verdict":"changes","tier":"medium","findings":[{"severity":"important","file":"a.cs","line":7,"summary":"breaks on null"}]}' > "$REVIEW_RESULT_FILE"; fi ;;
  52*review-main.md) echo '{"verdict":"changes","tier":"medium","findings":[{"severity":"important","file":"a.cs","line":7,"summary":"breaks on null"}]}' > "$REVIEW_RESULT_FILE" ;;
esac
echo "end $(basename "$PROMPT_FILE")" >> "$FAKE_DIR/events"
case "$PROMPT_FILE" in *review-*) [ -n "${REVIEW_RESULT_FILE:-}" ] || echo "no result file" >> "$FAKE_DIR/started" ;; esac
SH
printf '#!/bin/sh\necho "$*" >> "$FAKE_DIR/board"\n[ "$1" = move ] && [ -n "${FAKE_MOVE_FAIL:-}" ] && exit 1\nexit 0\n' > "$t/tools/board.sh"
chmod +x "$t/tools/agent-run.sh" "$t/tools/board.sh"
run() { # resets state, runs with the given env
  rm -f "$t/prcomments" "$t/events" "$t/fixfile"* "$t/prev"* "$t/comments" "$t/board" "$t/started" "$t/records" "$t/fallbacks" "$t/merged" "$t"/fixed* "$t"/rmain* "$t"/rsec*
  env PATH="$t/bin:$PATH" FAKE_DIR="$t" AGENT_BOARD_TOOL="$t/tools/board.sh" AGENT_REPO=o/r NUMBER=5 GITHUB_RUN_ID=77 MOVE_RETRY_DELAY=0 "$@" \
    bash "$t/tools/agent-issue-finish.sh" >/dev/null
}
fail() { echo "FAIL $1"; exit 1; }

# 1. A PR that passes the gate is merged and the card goes to Done.
run FAKE_OPEN=11 GATE_OK=11 FAKE_MERGED=11 FAKE_CLOSED=
grep -q '^move o/r 5 Done' "$t/board" || fail "1: card not Done"
[ ! -f "$t/comments" ] || fail "1: unexpected comment"

# 1a. A merged PR that says only "Part of #5": the issue stays open, the card goes to Inbox with a comment naming the PR.
run FAKE_OPEN= GATE_OK= FAKE_MERGED=11 FAKE_CLOSED= "FAKE_BODY=Part of #5"
grep -q '^move o/r 5 Inbox' "$t/board" && ! grep -q '^move o/r 5 Done' "$t/board" || fail "1a: card not Inbox"
grep -q 'PR #11 merged but delivers only a part' "$t/comments" || fail "1a: comment: $(cat "$t/comments" 2>/dev/null)"
# 1b. "Part of #5" with the fixed line: Done. Other closing words: Done.
run FAKE_OPEN= FAKE_MERGED=11 FAKE_CLOSED= "FAKE_BODY=Part of #5
Delivers all of #5"
grep -q '^move o/r 5 Done' "$t/board" || fail "1b: card not Done"
run FAKE_OPEN= FAKE_MERGED=11 FAKE_CLOSED= "FAKE_BODY=Resolves #5"
grep -q '^move o/r 5 Done' "$t/board" || fail "1b: Resolves not Done"
run FAKE_OPEN= FAKE_MERGED=11 FAKE_CLOSED= "FAKE_BODY=Closes #55"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "1b: #55 counted"

# 2. CI still red: exactly two fix runs, no reviews, card to Inbox with the failing row.
run FAKE_OPEN=13 FAKE_MERGED= FAKE_CLOSED=
[ "$(sort "$t/started")" = "$(printf 'fix-pr.md claude sonnet 13\nfix-pr.md claude sonnet 13')" ] || fail "2: expected exactly two fix runs, got: $(sort "$t/started")"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "2: card not Inbox"
grep -q 'FAIL  ci: not green: unit-tests' "$t/comments" || fail "2: comment lacks the failing gate line"
grep -q '@rzvdaniel' "$t/comments" || fail "2: the owner is not notified"

# 3. A review-only gap starts one run per missing review (no fix run); if the gate still fails the card goes to Inbox.
run FAKE_OPEN=12 FAKE_MERGED= FAKE_CLOSED=
[ "$(sort "$t/started")" = "$(printf 'review-main.md claude opus 12\nreview-security.md claude opus 12')" ] || fail "3: reviewers: $(sort "$t/started")"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "3: card not Inbox"
grep -q 'WAIT  review: none' "$t/comments" || fail "3: comment lacks review line"

# 3a. A failing non-review row starts one fix run, then the reviews once the rows pass; the PR merges.
run FAKE_OPEN=21 FAKE_MERGED=21 FAKE_CLOSED= AGENT_CLI=agy AGENT_MODEL=m1 AGENT_REVIEW_CLI=claude AGENT_REVIEW_MODEL=m2
[ "$(sort "$t/started")" = "$(printf 'fix-pr.md agy m1 21\nreview-main.md claude m2 21\nreview-security.md claude m2 21')" ] || fail "3a: sequence: $(sort "$t/started")"
grep -q '^21$' "$t/merged" || fail "3a: not merged"
grep -q '^move o/r 5 Done' "$t/board" || fail "3a: card not Done"

# 3b. claude and agy take the same review path: one run per missing review, the same jobs.
for tool in claude agy; do
  run FAKE_OPEN=23 FAKE_MERGED=23 FAKE_CLOSED= AGENT_REVIEW_CLI=$tool
  model=opus; [ "$tool" = agy ] && model=  # agy has its own default model
  [ "$(sort "$t/started")" = "$(printf 'review-main.md %s %s 23\nreview-security.md %s %s 23' $tool "$model" $tool "$model")" ] || fail "3b: $tool: $(sort "$t/started")"
done

# 3c. A PR failing only on hold and reviews (#2118): no fix run, reviews start, not merged, card to Inbox with the hold reason.
run FAKE_OPEN=31 FAKE_MERGED= FAKE_CLOSED=
[ "$(sort "$t/started")" = "$(printf 'review-main.md claude opus 31\nreview-security.md claude opus 31')" ] || fail "3c: started: $(sort "$t/started")"
[ ! -f "$t/merged" ] || fail "3c: held PR merged"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "3c: card not Inbox"
grep -q 'on hold: #5: waiting for the owner' "$t/comments" || fail "3c: comment lacks the hold reason"

# 3d. A malformed result is retried once and then counts as missing: two runs of the review, nothing recorded, no merge, Inbox.
run FAKE_OPEN=41 FAKE_MERGED= FAKE_CLOSED=
[ "$(grep -c 'review-main.md' "$t/started")" = 2 ] || fail "3d: main review not run exactly twice: $(sort "$t/started")"
[ ! -f "$t/rmain41" ] && [ ! -f "$t/merged" ] || fail "3d: a malformed result counted"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "3d: card not Inbox"
# 3e. A result that is malformed once and valid on the retry counts, and the PR merges.
run FAKE_OPEN=42 FAKE_MERGED=42 FAKE_CLOSED=
[ "$(grep -c 'review-main.md' "$t/started")" = 2 ] && [ "$(grep -c 'review-security.md' "$t/started")" = 2 ] || fail "3e: runs: $(sort "$t/started")"
grep -q '^42$' "$t/merged" || fail "3e: not merged"
# A result that is valid but cannot be posted does not rerun the review.
run FAKE_OPEN=43 FAKE_MERGED= FAKE_CLOSED=
[ "$(grep -c 'review-main.md' "$t/started")" = 1 ] || fail "3e: a posting failure reran the review: $(sort "$t/started")"
# A review that falls back to claude stays on opus, whatever the implementation fallback model is.
run FAKE_OPEN=23 FAKE_MERGED=23 FAKE_CLOSED= AGENT_REVIEW_CLI=agy AGENT_REVIEW_MODEL=gemini-4-hydrogen-high AGENT_FALLBACK_MODEL=sonnet
grep -q '^review-main.md opus$' "$t/fallbacks" || fail "3e: review fallback model: $(cat "$t/fallbacks")"
# A main review that raises the tier starts the security review in the same run.
run FAKE_OPEN=44 FAKE_MERGED=44 FAKE_CLOSED=
[ "$(sort "$t/started")" = "$(printf 'review-main.md claude opus 44\nreview-security.md claude opus 44')" ] || fail "3e: raised tier: $(sort "$t/started")"
grep -q '^44$' "$t/merged" || fail "3e: raised tier not merged"
# 3f. The review model is the given one, else opus for claude.
run FAKE_OPEN=23 FAKE_MERGED=23 FAKE_CLOSED= AGENT_REVIEW_MODEL=sonnet
grep -q 'review-main.md claude sonnet 23' "$t/started" || fail "3f: model: $(sort "$t/started")"
run FAKE_OPEN=23 FAKE_MERGED=23 FAKE_CLOSED=
grep -q 'review-main.md claude opus 23' "$t/started" || fail "3f: default model: $(sort "$t/started")"

# 3g. Both reviews start before either ends and before CI completes (#2120).
run FAKE_OPEN=12 FAKE_MERGED= FAKE_CLOSED=
[ "$(grep -v '^start fix' "$t/events" | tr '\n' ' ')" = "start review-main.md start review-security.md ci-done end review-main.md end review-security.md " ] ||
  [ "$(grep -v '^start fix' "$t/events" | tr '\n' ' ')" = "start review-security.md start review-main.md ci-done end review-security.md end review-main.md " ] ||
  [ "$(head -2 "$t/events" | grep -c '^start review')" = 2 ] && [ "$(sed -n 3p "$t/events")" = ci-done ] || fail "3g: events: $(tr '\n' ' ' < "$t/events")"
# 3h. Red CI and an Important finding reach exactly one fix run together; the re-review gets the earlier findings and the previous commit; it merges.
run FAKE_OPEN=51 FAKE_MERGED=51 FAKE_CLOSED=
[ "$(grep -c '^fix-pr.md' "$t/started")" = 1 ] || fail "3h: fix runs: $(sort "$t/started")"
grep -q 'unit-tests' "$t/fixfile51" && grep -q 'a.cs:7 breaks on null' "$t/fixfile51" || fail "3h: fix run lacks rows or findings: $(cat "$t/fixfile51")"
grep -q 'a.cs' "$t/prev51" && grep -q 'commit=aaaaaaaa' "$t/prev51" || fail "3h: re-review input: $(cat "$t/prev51")"
grep -Eq 'head=[0-9a-f]{8,}' "$t/prev51" || fail "3h: re-review lacks the commit under review: $(cat "$t/prev51")"
grep -q '^51$' "$t/merged" || fail "3h: not merged"
# 3i. Still failing after two fix rounds: no third, card to Inbox.
run FAKE_OPEN=52 FAKE_MERGED= FAKE_CLOSED=
[ "$(grep -c '^fix-pr.md' "$t/started")" = 2 ] || fail "3i: fix runs: $(sort "$t/started")"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "3i: card not Inbox"

# 3j. A low-tier PR without a review starts the main reviewer by itself (#2636), and no security review; then it merges.
run FAKE_OPEN=61 FAKE_MERGED=61 FAKE_CLOSED=
[ "$(sort "$t/started")" = "review-main.md claude opus 61" ] || fail "3j: started: $(sort "$t/started")"
grep -q '^61$' "$t/merged" || fail "3j: not merged"

# 4. No PR at all: Inbox with a reason. A PR closed unmerged: Inbox too.
run FAKE_OPEN= FAKE_MERGED= FAKE_CLOSED=
grep -q 'without an agent/5- pull request' "$t/comments" || fail "4: reason"
run FAKE_OPEN= FAKE_MERGED= FAKE_CLOSED= FAKE_ISSUE_STATE=CLOSED
grep -q '^move o/r 5 Done' "$t/board" || fail "4: closed issue without a PR not Done"
run FAKE_OPEN= FAKE_MERGED= FAKE_CLOSED=9
grep -q 'closed without merging' "$t/comments" || fail "4: closed reason"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "4: card not Inbox"
# 4a. An older merged PR and a newer open one (second round, #2317): Inbox, not Done. A newer merged PR with an older closed one is Done.
run FAKE_OPEN=12 FAKE_MERGED=11 FAKE_CLOSED=
grep -q '^move o/r 5 Inbox' "$t/board" || fail "4a: card not Inbox"
! grep -q '^move o/r 5 Done' "$t/board" || fail "4a: card Done on an earlier round"
run FAKE_OPEN= FAKE_MERGED=12 FAKE_CLOSED=9
grep -q '^move o/r 5 Done' "$t/board" || fail "4b: card not Done"
# 5. A running branch check (#2134): no fix round, merge, Inbox comment or card move; reviews run; a deferred comment on the PR.
run FAKE_OPEN=13 FAKE_MERGED= FAKE_CLOSED= FAKE_CHECK=pending
! grep -q fix-pr "$t/started" 2>/dev/null || fail "5: fix round while the check runs"
[ ! -f "$t/comments" ] && ! grep -q '^move' "$t/board" && [ ! -f "$t/merged" ] || fail "5: judged while the check runs"
run FAKE_OPEN=12 FAKE_MERGED= FAKE_CLOSED= FAKE_CHECK=pending
[ "$(sort "$t/started")" = "$(printf 'review-main.md claude opus 12\nreview-security.md claude opus 12')" ] || fail "5: reviews: $(sort "$t/started")"
[ "$(grep -c 'automaton-deferred a* run=77' "$t/prcomments")" = 1 ] || fail "5: not exactly one deferred comment"
! grep -q ci-done "$t/events" || fail "5: waited for CI while the check runs"
[ ! -f "$t/comments" ] && ! grep -q '^move' "$t/board" || fail "5: judged while the check runs"
# 5a. A check found running after the fix round also keeps the card Running.
run FAKE_OPEN=52 FAKE_MERGED= FAKE_CLOSED= FAKE_CHECK_AFTER_FIX=pending
[ ! -f "$t/comments" ] && ! grep -q '^move' "$t/board" || fail "5a: judged while the check runs"
# 5b. The check completed after this run deferred the PR: the settle step still leaves the card to install-check-finish.
echo '<!-- automaton-deferred aaaa run=77 -->' > "$t/prcomments"; rm -f "$t/board" "$t/comments"
env PATH="$t/bin:$PATH" FAKE_DIR="$t" AGENT_BOARD_TOOL="$t/tools/board.sh" AGENT_REPO=o/r NUMBER=5 GITHUB_RUN_ID=77 STEP=settle \
  FAKE_OPEN=12 FAKE_MERGED= FAKE_CLOSED= bash "$t/tools/agent-issue-finish.sh" >/dev/null
[ ! -f "$t/comments" ] && ! grep -q '^move' "$t/board" || fail "5b: settle moved a deferred card"
# 6. A passing PR whose merge fails (#2198): the comment says so, and names a conflict.
run FAKE_OPEN=11 GATE_OK=11 FAKE_MERGED= FAKE_CLOSED= FAKE_MERGE_FAIL=1 FAKE_MERGEABLE=CONFLICTING
grep -q 'PR #11 passes the gate but was not merged: it has conflicts with main' "$t/comments" || fail "6: conflict reason: $(cat "$t/comments")"
run FAKE_OPEN=11 GATE_OK=11 FAKE_MERGED= FAKE_CLOSED= FAKE_MERGE_FAIL=1
grep -q 'PR #11 passes the gate but was not merged\.' "$t/comments" || fail "6: reason: $(cat "$t/comments")"
# 6a. A gate that fails on the mergeable row: no fix round, Inbox comment carries the row.
run FAKE_OPEN=32 FAKE_MERGED= FAKE_CLOSED=
! grep -q fix-pr "$t/started" 2>/dev/null || fail "6a: fix round for a conflict"
grep -q 'FAIL  mergeable: the pull request conflicts with main' "$t/comments" || fail "6a: comment: $(cat "$t/comments" 2>/dev/null)"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "6a: card not Inbox"
# 5c. A failed branch check: no fix round, Inbox.
run FAKE_OPEN=13 FAKE_MERGED= FAKE_CLOSED= FAKE_CHECK=failed
! grep -q fix-pr "$t/started" 2>/dev/null || fail "5c: fix round after a failed check"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "5c: card not Inbox"
rc=0; run FAKE_OPEN= FAKE_MERGED=11 FAKE_CLOSED= FAKE_MOVE_FAIL=1 || rc=$?
[ "$rc" != 0 ] || fail "7: exit 0 after a failed move"
[ "$(grep -c '^move o/r 5 Done' "$t/board")" = 3 ] || fail "7: expected 3 tries: $(cat "$t/board")"
[ "$(grep -c 'could not be moved to Done' "$t/comments")" = 1 ] || fail "7: comment: $(cat "$t/comments" 2>/dev/null)"
printf '#!/bin/sh\necho "$*" >> "$FAKE_DIR/board"\nif [ "$1" = move ] && [ "$(grep -c "^move" "$FAKE_DIR/board")" = 1 ]; then exit 1; fi\nexit 0\n' > "$t/tools/board.sh"
run FAKE_OPEN= FAKE_MERGED=11 FAKE_CLOSED=
[ "$(grep -c '^move o/r 5 Done' "$t/board")" = 2 ] && [ ! -f "$t/comments" ] || fail "7a: retry: $(cat "$t/board")"
printf '#!/bin/sh\necho "$*" >> "$FAKE_DIR/board"\nexit 0\n' > "$t/tools/board.sh"
run STEP=skipped FAKE_OPEN= FAKE_MERGED= FAKE_CLOSED=
[ "$(grep -c '^move o/r 5 Inbox' "$t/board")" = 1 ] && [ "$(wc -l < "$t/comments")" = 1 ] && grep -q 'was skipped' "$t/comments" || fail "8: skipped: $(cat "$t/board" "$t/comments")"
echo PASS
