#!/usr/bin/env bash
# Test .agents/tools/agent-issue-finish.sh with fake gh, merge-gate, agent-run and board:
# merged PR -> Done; failing gate -> Inbox with the failing gate lines in the comment; no PR -> Inbox; review-only gap starts reviewers;
# a failing non-review row gets one fix run first; still failing -> Inbox, no second fix.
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
  "pr view") echo aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa ;;
  "issue comment") echo "$*" >> "$FAKE_DIR/comments" ;;
esac
exit 0
SH
chmod +x "$t/bin/gh"; printf '#!/bin/sh\nshift; shift\nexit 0\n' > "$t/bin/timeout"; chmod +x "$t/bin/timeout"
cat > "$t/tools/merge-gate.py" <<'PY'
import os, sys
pr = sys.argv[1]; d = os.environ["FAKE_DIR"]
has = lambda n: os.path.exists(f"{d}/{n}")
if "--record" in sys.argv:  # --record <kind> --result <file> --commit <sha>: PR 41 is always malformed, PR 42 only on the first try, PR 43 cannot be posted
    kind = sys.argv[sys.argv.index("--record") + 1]
    open(d + "/records", "a").write(f"{pr} {kind} {sys.argv[sys.argv.index('--commit') + 1][:4]}\n")
    tries = sum(1 for l in open(d + "/records") if l.split()[:2] == [pr, kind])
    if pr == "41" or (pr == "42" and tries == 1):
        sys.exit(3)
    if pr == "43":
        sys.exit(1)
    open(d + f"/{'rmain' if kind == 'main' else 'rsec'}{pr}", "w").close(); sys.exit(0)
if "--merge" in sys.argv and (pr in os.environ.get("GATE_OK", "").split() or (pr in ("21", "23", "41", "42") and has(f"rmain{pr}") and has(f"rsec{pr}"))):
    open(d + "/merged", "a").write(pr + "\n"); sys.exit(0)
if pr == "12":
    print("PASS  ci: green\nFAIL  review: none\nFAIL  security: none\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "31":  # held and missing reviews: no fix round, reviews run, never merged
    print("PASS  ci: green\nFAIL  hold: on hold: #5: waiting for the owner\nFAIL  review: none\nFAIL  security: none\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "13":  # CI stays red whatever the fix round does
    print("FAIL  ci: not green: unit-tests\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "21" and not has("fixed21"):  # red CI until the fix round ran, then only the reviews are missing
    print("FAIL  ci: not green: unit-tests\nFAIL  review: none\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "44" and not has("rsec44"):  # the security row appears only once the main review raised the tier
    print("FAIL  security: none" if has("rmain44") else "FAIL  review: none"); sys.exit(1)
if pr == "44" and "--merge" in sys.argv:
    open(d + "/merged", "a").write(pr + "\n"); sys.exit(0)
if pr in ("21", "23", "41", "42", "43") and not (has(f"rmain{pr}") and has(f"rsec{pr}")):
    print("PASS  ci: green\nFAIL  review: none\nFAIL  security: none\nMERGE GATE: FAIL"); sys.exit(1)
sys.exit(0 if pr in ("21", "23") or pr in os.environ.get("GATE_OK", "").split() else 1)
PY
cat > "$t/tools/agent-run.sh" <<'SH'
#!/bin/sh
n=${PR_URL##*/}
echo "$(basename "$PROMPT_FILE") $AGENT_CLI $AGENT_MODEL $n" >> "$FAKE_DIR/started"
echo "$(basename "$PROMPT_FILE") ${AGENT_FALLBACK_MODEL:-}" >> "$FAKE_DIR/fallbacks"
case "$PROMPT_FILE" in
  *fix-pr.md) touch "$FAKE_DIR/fixed$n" ;;
esac
case "$PROMPT_FILE" in *review-*) [ -n "${REVIEW_RESULT_FILE:-}" ] || echo "no result file" >> "$FAKE_DIR/started" ;; esac
SH
printf '#!/bin/sh\necho "$*" >> "$FAKE_DIR/board"\n' > "$t/tools/board.sh"
chmod +x "$t/tools/agent-run.sh" "$t/tools/board.sh"
run() { # resets state, runs with the given env
  rm -f "$t/comments" "$t/board" "$t/started" "$t/records" "$t/fallbacks" "$t/merged" "$t"/fixed* "$t"/rmain* "$t"/rsec*
  env PATH="$t/bin:$PATH" FAKE_DIR="$t" AGENT_BOARD_TOOL="$t/tools/board.sh" AGENT_REPO=o/r NUMBER=5 "$@" \
    bash "$t/tools/agent-issue-finish.sh" >/dev/null
}
fail() { echo "FAIL $1"; exit 1; }

# 1. A PR that passes the gate is merged and the card goes to Done.
run FAKE_OPEN=11 GATE_OK=11 FAKE_MERGED=11 FAKE_CLOSED=
grep -q '^move o/r 5 Done' "$t/board" || fail "1: card not Done"
[ ! -f "$t/comments" ] || fail "1: unexpected comment"

# 2. CI still red after the one fix round: exactly one fix run, no reviews, no second fix, card to Inbox with the failing row.
run FAKE_OPEN=13 FAKE_MERGED= FAKE_CLOSED=
[ "$(cat "$t/started")" = "fix-pr.md claude sonnet 13" ] || fail "2: expected exactly one fix run, got: $(cat "$t/started")"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "2: card not Inbox"
grep -q 'FAIL  ci: not green: unit-tests' "$t/comments" || fail "2: comment lacks the failing gate line"

# 3. A review-only gap starts one run per missing review (no fix run); if the gate still fails the card goes to Inbox.
run FAKE_OPEN=12 FAKE_MERGED= FAKE_CLOSED=
[ "$(cat "$t/started")" = "$(printf 'review-main.md claude opus 12\nreview-security.md claude opus 12')" ] || fail "3: reviewers: $(cat "$t/started")"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "3: card not Inbox"
grep -q 'FAIL  review: none' "$t/comments" || fail "3: comment lacks review line"

# 3a. A failing non-review row starts one fix run, then the reviews once the rows pass; the PR merges.
run FAKE_OPEN=21 FAKE_MERGED=21 FAKE_CLOSED= AGENT_CLI=agy AGENT_MODEL=m1 AGENT_REVIEW_CLI=claude AGENT_REVIEW_MODEL=m2
[ "$(cat "$t/started")" = "$(printf 'fix-pr.md agy m1 21\nreview-main.md claude m2 21\nreview-security.md claude m2 21')" ] || fail "3a: sequence: $(cat "$t/started")"
grep -q '^21$' "$t/merged" || fail "3a: not merged"
grep -q '^move o/r 5 Done' "$t/board" || fail "3a: card not Done"

# 3b. claude and agy take the same review path: one run per missing review, the same jobs.
for tool in claude agy; do
  run FAKE_OPEN=23 FAKE_MERGED=23 FAKE_CLOSED= AGENT_REVIEW_CLI=$tool
  model=opus; [ "$tool" = agy ] && model=  # agy has its own default model
  [ "$(cat "$t/started")" = "$(printf 'review-main.md %s %s 23\nreview-security.md %s %s 23' $tool "$model" $tool "$model")" ] || fail "3b: $tool: $(cat "$t/started")"
done

# 3c. A PR failing only on hold and reviews (#2118): no fix run, reviews start, not merged, card to Inbox with the hold reason.
run FAKE_OPEN=31 FAKE_MERGED= FAKE_CLOSED=
[ "$(cat "$t/started")" = "$(printf 'review-main.md claude opus 31\nreview-security.md claude opus 31')" ] || fail "3c: started: $(cat "$t/started")"
[ ! -f "$t/merged" ] || fail "3c: held PR merged"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "3c: card not Inbox"
grep -q 'on hold: #5: waiting for the owner' "$t/comments" || fail "3c: comment lacks the hold reason"

# 3d. A malformed result is retried once and then counts as missing: two runs of the review, nothing recorded, no merge, Inbox.
run FAKE_OPEN=41 FAKE_MERGED= FAKE_CLOSED=
[ "$(grep -c 'review-main.md' "$t/started")" = 2 ] || fail "3d: main review not run exactly twice: $(cat "$t/started")"
[ ! -f "$t/rmain41" ] && [ ! -f "$t/merged" ] || fail "3d: a malformed result counted"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "3d: card not Inbox"
# 3e. A result that is malformed once and valid on the retry counts, and the PR merges.
run FAKE_OPEN=42 FAKE_MERGED=42 FAKE_CLOSED=
[ "$(grep -c 'review-main.md' "$t/started")" = 2 ] && [ "$(grep -c 'review-security.md' "$t/started")" = 2 ] || fail "3e: runs: $(cat "$t/started")"
grep -q '^42$' "$t/merged" || fail "3e: not merged"
# A result that is valid but cannot be posted does not rerun the review.
run FAKE_OPEN=43 FAKE_MERGED= FAKE_CLOSED=
[ "$(grep -c 'review-main.md' "$t/started")" = 1 ] || fail "3e: a posting failure reran the review: $(cat "$t/started")"
# A review that falls back to claude stays on opus, whatever the implementation fallback model is.
run FAKE_OPEN=23 FAKE_MERGED=23 FAKE_CLOSED= AGENT_REVIEW_CLI=agy AGENT_REVIEW_MODEL=gemini-4-hydrogen-high AGENT_FALLBACK_MODEL=sonnet
grep -q '^review-main.md opus$' "$t/fallbacks" || fail "3e: review fallback model: $(cat "$t/fallbacks")"
# A main review that raises the tier starts the security review in the same run.
run FAKE_OPEN=44 FAKE_MERGED=44 FAKE_CLOSED=
[ "$(cat "$t/started")" = "$(printf 'review-main.md claude opus 44\nreview-security.md claude opus 44')" ] || fail "3e: raised tier: $(cat "$t/started")"
grep -q '^44$' "$t/merged" || fail "3e: raised tier not merged"
# 3f. The review model is the given one, else opus for claude.
run FAKE_OPEN=23 FAKE_MERGED=23 FAKE_CLOSED= AGENT_REVIEW_MODEL=sonnet
grep -q 'review-main.md claude sonnet 23' "$t/started" || fail "3f: model: $(cat "$t/started")"
run FAKE_OPEN=23 FAKE_MERGED=23 FAKE_CLOSED=
grep -q 'review-main.md claude opus 23' "$t/started" || fail "3f: default model: $(cat "$t/started")"

# 4. No PR at all: Inbox with a reason. A PR closed unmerged: Inbox too.
run FAKE_OPEN= FAKE_MERGED= FAKE_CLOSED=
grep -q 'without an agent/5- pull request' "$t/comments" || fail "4: reason"
run FAKE_OPEN= FAKE_MERGED= FAKE_CLOSED=9
grep -q 'closed without merging' "$t/comments" || fail "4: closed reason"
grep -q '^move o/r 5 Inbox' "$t/board" || fail "4: card not Inbox"
echo PASS
