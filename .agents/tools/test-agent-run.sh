#!/usr/bin/env bash
# Test agent-run.sh with fake claude/agy/gh and a temp repo: shared checkout stays on main, worktree removed after the run.
set -euo pipefail
unset AGENT_CLI AGENT_MODEL AGENT_REPO AGENT_RECORD AGENT_EFFORT AGENT_FALLBACK_CLI AGENT_FALLBACK_MODEL AGENT_TASK_TIMEOUT AGENT_AGY_TIMEOUT AGENT_TIMEOUT_KILL_AFTER ISSUE_URL PR_URL
tools=$(cd "$(dirname "$0")" && pwd)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
git init -q --bare "$t/origin.git"
git clone -q "$t/origin.git" "$t/base" 2>/dev/null
cd "$t/base"; git checkout -q -b main
git -c user.name=t -c user.email=t@t commit -q --allow-empty -m one; echo p > prompt.md; git add .
git -c user.name=t -c user.email=t@t commit -q -m two; git push -q origin main
git checkout -q -b feature   # a previous job left the checkout on a branch
mkdir "$t/bin" "$t/work"; mkdir "$t/work/stale"
printf '#!/bin/sh\npwd > "%s/cwd"\ngit checkout -q -b job-branch\n' "$t" > "$t/bin/claude"; chmod +x "$t/bin/claude"
HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=prompt.md GITHUB_RUN_ID=7 bash "$tools/agent-run.sh"
[ "$(cat "$t/cwd")" = "$t/work/7-1" ] || { echo "FAIL: ran in $(cat "$t/cwd")"; exit 1; }
[ "$(git -C "$t/base" branch --show-current)" = main ] || { echo "FAIL: shared checkout not on main"; exit 1; }
[ -z "$(ls "$t/work")" ] || { echo "FAIL: leftover worktree"; exit 1; }
[ "$(git -C "$t/base" worktree list | wc -l)" = 1 ] || { echo "FAIL: worktree registered"; exit 1; }
# an issue from another repository runs in a worktree of ~/<repo>, with the prompt from the automaton checkout,
# and gets the Automaton agents and skills it lacks (its own files win, and the copies are never seen by git)
mkdir -p "$t/base/.claude/agents" "$t/base/.agents/skills/s1"
echo ours > "$t/base/.claude/agents/automaton-reviewer.md"; echo ours > "$t/base/.claude/agents/shared.md"; echo skill > "$t/base/.agents/skills/s1/SKILL.md"
git init -q --bare "$t/other.git"; git clone -q "$t/other.git" "$t/home/other" 2>/dev/null
cd "$t/home/other"; git checkout -q -b main; mkdir -p .claude/agents; echo theirs > .claude/agents/shared.md; git add .
git -c user.name=t -c user.email=t@t commit -q -m one; git push -q origin main; cd "$t/base"
printf '#!/bin/sh
pwd > "%s/cwd"
cat .claude/agents/automaton-reviewer.md .claude/agents/shared.md .agents/skills/s1/SKILL.md > "%s/seen" 2>&1
git status --porcelain > "%s/status"
' "$t" "$t" "$t" > "$t/bin/claude"
HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=prompt.md AGENT_REPO=o/other GITHUB_RUN_ID=8 bash "$tools/agent-run.sh"
[ "$(cat "$t/cwd")" = "$t/work/8-1" ] || { echo "FAIL: other repo ran in $(cat "$t/cwd")"; exit 1; }
[ "$(cat "$t/seen" | tr '
' ' ')" = "ours theirs skill " ] || { echo "FAIL: agents/skills not copied right: $(cat "$t/seen")"; exit 1; }
[ ! -s "$t/status" ] || { echo "FAIL: copies show in git status: $(cat "$t/status")"; exit 1; }
[ "$(git -C "$t/home/other" worktree list | wc -l)" = 1 ] || { echo "FAIL: other repo worktree left"; exit 1; }
[ "$(git -C "$t/base" worktree list | wc -l)" = 1 ] || { echo "FAIL: automaton worktree used for other repo"; exit 1; }
# #1871: a run for another repository fast-forwards the automaton checkout and re-runs a changed agent-run.sh
mkdir -p "$t/base/.agents/tools"; cp -r "$tools/agent-run.sh" "$tools/agents" "$t/base/.agents/tools/"
git -C "$t/base" add -f .; git -C "$t/base" -c user.name=t -c user.email=t@t commit -q -m tools; git -C "$t/base" push -q origin main
git clone -q -b main "$t/origin.git" "$t/upd" 2>/dev/null; cd "$t/upd"
{ cat "$tools/agent-run.sh"; echo '# new version marker'; } > .agents/tools/agent-run.sh
echo newprompt > prompt.md
git -c user.name=t -c user.email=t@t commit -q -am newer; git push -q origin main; cd "$t/base"
printf '#!/bin/sh
cat "%s/base/.agents/tools/agent-run.sh" | grep -c "new version marker" > "%s/marker"
' "$t" "$t" > "$t/bin/claude"
HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=prompt.md AGENT_REPO=o/other GITHUB_RUN_ID=10 bash "$t/base/.agents/tools/agent-run.sh"
[ "$(git -C "$t/base" rev-parse HEAD)" = "$(git -C "$t/base" rev-parse origin/main)" ] || { echo "FAIL: automaton checkout not fast-forwarded"; exit 1; }
[ "$(cat "$t/marker")" -ge 1 ] || { echo "FAIL: new script not present"; exit 1; }
# AGENT_CLI=agy (#1864): agy runs with its default model; a failed agy run, or one that leaves no PR, reruns once on claude,
# from a clean worktree, and AGENT_RECORD posts the tool line on the issue.
printf '#!/bin/sh
echo "agy $*" >> "%s/calls"
touch agy-left-this
exit "${FAKE_AGY_RC:-0}"
' "$t" > "$t/bin/agy"
printf '#!/bin/sh
echo "claude $*" | cut -c1-40 >> "%s/calls"
[ -e agy-left-this ] && echo dirty >> "%s/calls"
exit 0
' "$t" "$t" > "$t/bin/claude"
printf '#!/bin/sh
case "$1 $2" in "pr list") echo "${FAKE_PRS:-1}";; "issue comment") echo "$*" >> "%s/comments";; esac
' "$t" > "$t/bin/gh"
chmod +x "$t/bin/agy" "$t/bin/claude" "$t/bin/gh"
run_agy() { rm -f "$t/calls" "$t/comments"; HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=prompt.md   AGENT_CLI=agy AGENT_RECORD=1 ISSUE_URL=https://github.com/o/automaton/issues/42 GITHUB_RUN_ID=9 "$@" bash "$tools/agent-run.sh"; }
run_agy env FAKE_AGY_RC=0 FAKE_PRS=1
grep -q -- "--model gemini-4-hydrogen-high" "$t/calls" || { echo "FAIL: agy model: $(cat "$t/calls")"; exit 1; }
! grep -q '^claude' "$t/calls" || { echo "FAIL: claude ran after a good agy run"; exit 1; }
grep -q "tool agy, model gemini-4-hydrogen-high, .* fallback: no" "$t/comments" || { echo "FAIL: record: $(cat "$t/comments")"; exit 1; }
run_agy env FAKE_AGY_RC=1 FAKE_PRS=1
grep -q '^claude' "$t/calls" || { echo "FAIL: no claude fallback after agy failed"; exit 1; }
! grep -q dirty "$t/calls" || { echo "FAIL: claude saw agy's leftovers"; exit 1; }
grep -q "tool claude, model sonnet, .* fallback: yes" "$t/comments" || { echo "FAIL: fallback record: $(cat "$t/comments")"; exit 1; }
run_agy env FAKE_AGY_RC=0 FAKE_PRS=0
grep -q '^claude' "$t/calls" || { echo "FAIL: no claude fallback when agy left no PR"; exit 1; }
# the claude fallback in another repository still has the Automaton agents and skills (clean -x removed the copies)
printf '#!/bin/sh
echo "claude" >> "%s/calls"
[ -f .claude/agents/automaton-reviewer.md ] && [ -f .agents/skills/s1/SKILL.md ] && echo agents-ok >> "%s/calls"
exit 0
' "$t" "$t" > "$t/bin/claude"
run_agy env FAKE_AGY_RC=1 FAKE_PRS=1 AGENT_REPO=o/other
grep -q agents-ok "$t/calls" || { echo "FAIL: fallback in another repo lost the agents: $(cat "$t/calls")"; exit 1; }
# #1933: a run that sleeps past AGENT_TASK_TIMEOUT is stopped at the cap (exit 124) and posts a sanitized, bounded, indented hand-off comment;
# the fallback gets only what is left of the cap, not a new budget.
printf '#!/bin/sh
echo "step 1 done"
echo "Authorization: Bearer FAKE_BEARER_12345"
echo "token=ghp_FAKEGITHUBTOKEN"
echo "sk-ant-oat01-FAKE_CLAUDE_OAUTH"
echo "AGE-SECRET-KEY-1FAKEAGEKEY"
echo "literal-oauth-secret-value"
echo "\`\`\`"
echo "INJECTED_TOP_LEVEL_TEXT"
echo "\`\`\`"
echo "last error: stuck waiting"
sleep 10
' > "$t/bin/agy"
printf '#!/bin/sh\necho "claude-fallback-ran" >> "%s/calls"\nsleep 10\n' "$t" > "$t/bin/claude"
chmod +x "$t/bin/agy" "$t/bin/claude"
rm -f "$t/calls" "$t/comments"
rc=0
HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=prompt.md \
  AGENT_CLI=agy AGENT_TASK_TIMEOUT=2s CLAUDE_CODE_OAUTH_TOKEN="literal-oauth-secret-value" \
  ISSUE_URL=https://github.com/o/automaton/issues/42 GITHUB_RUN_ID=11 \
  bash "$tools/agent-run.sh" || rc=$?
[ "$rc" = 124 ] || { echo "FAIL: expected exit 124 on cap, got $rc"; exit 1; }
[ ! -f "$t/calls" ] || { echo "FAIL: fallback ran after cap was already exhausted: $(cat "$t/calls")"; exit 1; }
grep -q "hit the 2s time cap" "$t/comments" || { echo "FAIL: missing cap hand-off comment: $(cat "$t/comments")"; exit 1; }
grep -q "untrusted raw tool output" "$t/comments" || { echo "FAIL: missing untrusted data label: $(cat "$t/comments")"; exit 1; }
grep -q "    last error: stuck waiting" "$t/comments" || { echo "FAIL: cap hand-off comment missing indented log tail: $(cat "$t/comments")"; exit 1; }
! grep -qE "FAKE_BEARER_12345|ghp_FAKEGITHUBTOKEN|sk-ant-oat01|AGE-SECRET-KEY|literal-oauth-secret-value" "$t/comments" \
  || { echo "FAIL: secret leaked into hand-off comment: $(cat "$t/comments")"; exit 1; }
! grep -q '^```' "$t/comments" || { echo "FAIL: unindented code fence in hand-off comment: $(cat "$t/comments")"; exit 1; }
grep -q '    INJECTED_TOP_LEVEL_TEXT' "$t/comments" || { echo "FAIL: fence breakout not neutralized: $(cat "$t/comments")"; exit 1; }
# #1933: byte cap keeps comment well under GitHub's 65,536-char limit even with 40 huge lines
printf '#!/bin/sh\ni=0; while [ "$i" -lt 45 ]; do printf "%%02000d\\n" "$i"; i=$((i+1)); done\nsleep 10\n' > "$t/bin/claude"
chmod +x "$t/bin/claude"
rm -f "$t/comments"
rc=0
HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=prompt.md \
  AGENT_CLI=claude AGENT_TASK_TIMEOUT=1s ISSUE_URL=https://github.com/o/automaton/issues/42 GITHUB_RUN_ID=12 \
  bash "$tools/agent-run.sh" || rc=$?
[ "$rc" = 124 ] || { echo "FAIL: expected exit 124 on large-log cap, got $rc"; exit 1; }
comment_bytes=$(wc -c < "$t/comments")
[ "$comment_bytes" -gt 100 ] && [ "$comment_bytes" -lt 10000 ] || { echo "FAIL: hand-off comment size out of bounds: $comment_bytes"; exit 1; }
# #1933: exit 137 (SIGKILL after ignoring SIGTERM) also posts the hand-off comment
printf '#!/bin/sh\ntrap "" TERM\necho "hung ignoring sigterm"\nwhile true; do sleep 1; done\n' > "$t/bin/claude"
chmod +x "$t/bin/claude"
rm -f "$t/comments"
rc=0
HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=prompt.md \
  AGENT_CLI=claude AGENT_TASK_TIMEOUT=1s AGENT_TIMEOUT_KILL_AFTER=1 ISSUE_URL=https://github.com/o/automaton/issues/42 GITHUB_RUN_ID=13 \
  bash "$tools/agent-run.sh" || rc=$?
[ "$rc" = 137 ] || { echo "FAIL: expected exit 137 on SIGKILL cap, got $rc"; exit 1; }
grep -q "    hung ignoring sigterm" "$t/comments" || { echo "FAIL: exit 137 did not post hand-off comment: $(cat "$t/comments")"; exit 1; }
# #1933: split budget gives fallback only the remaining time in the shared cap
printf '#!/bin/sh\necho "agy-ran" >> "%s/calls"\nsleep 10\n' "$t" > "$t/bin/agy"
printf '#!/bin/sh\necho "claude-fallback-ran" >> "%s/calls"\necho "fallback tail"\nsleep 10\n' "$t" > "$t/bin/claude"
chmod +x "$t/bin/agy" "$t/bin/claude"
rm -f "$t/calls" "$t/comments"
rc=0
HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=prompt.md \
  AGENT_CLI=agy AGENT_AGY_TIMEOUT=1s AGENT_TASK_TIMEOUT=3s ISSUE_URL=https://github.com/o/automaton/issues/42 GITHUB_RUN_ID=14 \
  bash "$tools/agent-run.sh" || rc=$?
[ "$rc" = 124 ] || { echo "FAIL: expected exit 124 on split-budget cap, got $rc"; exit 1; }
grep -q "claude-fallback-ran" "$t/calls" || { echo "FAIL: fallback did not run with remaining budget: $(cat "$t/calls")"; exit 1; }
grep -q "fallback: yes" "$t/comments" || { echo "FAIL: split-budget hand-off comment missing fallback: yes: $(cat "$t/comments")"; exit 1; }
# #1933: review runs do not post raw reviewer transcripts on timeout
cp "$t/base/prompt.md" "$t/base/review-main.md"
rm -f "$t/comments"
rc=0
HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE=review-main.md \
  AGENT_CLI=claude AGENT_TASK_TIMEOUT=1s ISSUE_URL=https://github.com/o/automaton/issues/42 GITHUB_RUN_ID=15 \
  bash "$tools/agent-run.sh" || rc=$?
[ "$rc" = 124 ] || { echo "FAIL: expected exit 124 on review cap, got $rc"; exit 1; }
[ ! -f "$t/comments" ] || { echo "FAIL: review run posted raw transcript comment: $(cat "$t/comments")"; exit 1; }
# #1914: agy gets the skip-reviews note on implement prompts, not on review prompts
printf '#!/bin/sh\nprintf "%%s" "$2" >> "%s/agy-prompt"\n' "$t" > "$t/bin/agy"
chmod +x "$t/bin/agy"
for pf in prompt.md review-main.md review-security.md; do
  cp "$t/base/prompt.md" "$t/base/$pf" 2>/dev/null || true
  rm -f "$t/agy-prompt"
  HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE="$pf" \
    AGENT_CLI=agy ISSUE_URL=https://github.com/o/automaton/issues/42 GITHUB_RUN_ID=16 bash "$tools/agent-run.sh" || true
  [ -s "$t/agy-prompt" ] || { echo "FAIL: agy got no prompt for $pf"; exit 1; }
  if [ "$pf" = prompt.md ]; then
    grep -q "cannot start subagents" "$t/agy-prompt" || { echo "FAIL: implement prompt lost the skip-reviews note"; exit 1; }
  else
    ! grep -q "cannot start subagents" "$t/agy-prompt" || { echo "FAIL: $pf got the skip-reviews note"; exit 1; }
  fi
done
# muse is treated like agy: its own default model, --reasoning-effort from AGENT_EFFORT, the skip-reviews note on implement prompts
# only, no Claude token, and a Claude fallback after a failed run
cat > "$t/bin/muse" <<'M'
#!/bin/sh
echo "muse $*" >> "$T/calls"
printf '%s' "$CLAUDE_CODE_OAUTH_TOKEN" > "$T/muse-token"
exit "${FAKE_MUSE_RC:-0}"
M
printf '#!/bin/sh\necho "gh $*" >> "%s/gh-calls"\ncase "$*" in *"pr list"*) echo "${FAKE_PRS:-1}" ;; esac\n' "$t" > "$t/bin/gh"
printf '#!/bin/sh\necho "claude $*" >> "%s/calls"\n' "$t" > "$t/bin/claude"
chmod +x "$t/bin/muse" "$t/bin/gh" "$t/bin/claude"
run_muse() {
  rm -f "$t/calls" "$t/muse-token"
  T="$t" HOME="$t/home" PATH="$t/bin:$PATH" AGENT_WORKDIR="$t/base" AGENT_WORK_ROOT="$t/work" PROMPT_FILE="${PF:-prompt.md}" \
    AGENT_CLI=muse CLAUDE_CODE_OAUTH_TOKEN=muse-must-not-see-this "$@" GITHUB_RUN_ID=17 bash "$tools/agent-run.sh" || true
}
run_muse env AGENT_EFFORT=medium
grep -q -- "^muse exec --model muse-spark-1.3 --contributor-mode off --approval-mode never --reasoning-effort medium " "$t/calls" || { echo "FAIL: muse call: $(cat "$t/calls")"; exit 1; }
grep -q "cannot start subagents" "$t/calls" || { echo "FAIL: muse implement prompt lost the skip-reviews note"; exit 1; }
[ ! -s "$t/muse-token" ] || { echo "FAIL: muse saw the Claude token"; exit 1; }
run_muse env AGENT_MODEL=muse-wonder-1.0
grep -q -- "--model muse-wonder-1.0 --contributor-mode off --approval-mode never [^-]" "$t/calls" && ! grep -q -- "--reasoning-effort" "$t/calls" || { echo "FAIL: muse without AGENT_EFFORT: $(cat "$t/calls")"; exit 1; }
run_muse env AGENT_MODEL=muse-spark-1.3-contributor
grep -q -- "^muse exec --model muse-spark-1.3 --contributor-mode on --approval-mode never " "$t/calls" || { echo "FAIL: contributor model: $(cat "$t/calls")"; exit 1; }
PF=review-main.md run_muse env
! grep -q "cannot start subagents" "$t/calls" || { echo "FAIL: muse review prompt got the skip-reviews note"; exit 1; }
run_muse env FAKE_MUSE_RC=1
grep -q '^claude' "$t/calls" || { echo "FAIL: no claude fallback after muse failed: $(cat "$t/calls")"; exit 1; }
# the adapter's own models and check, with a fake muse and a fake sign-in file
printf '#!/bin/sh\nprintf "muse-wonder-1.0  Wonder\nmuse-spark-1.3\n"\n' > "$t/bin/muse"
[ "$(PATH="$t/bin:$PATH" HOME="$t/home" bash "$tools/agents/muse.sh" models | tr '\t\n' ' ')" = "muse-wonder-1.0 muse-wonder-1.0 muse-spark-1.3 muse-spark-1.3 muse-spark-1.3-contributor muse-spark-1.3-contributor muse-spark-1.2-contributor muse-spark-1.2-contributor " ] || { echo "FAIL: muse models"; exit 1; }
! PATH="$t/bin:$PATH" HOME="$t/home" bash "$tools/agents/muse.sh" check || { echo "FAIL: muse check passed without a sign-in"; exit 1; }
mkdir -p "$t/home/.config/muse"; echo '{}' > "$t/home/.config/muse/auth.json"
PATH="$t/bin:$PATH" HOME="$t/home" bash "$tools/agents/muse.sh" check || { echo "FAIL: muse check failed when signed in"; exit 1; }
echo "PASS"
