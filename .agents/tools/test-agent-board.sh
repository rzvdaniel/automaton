#!/usr/bin/env bash
# Offline test of agent-board.sh pick with a fake gh. Run: bash .agents/tools/test-agent-board.sh
set -euo pipefail
d=$(dirname "$(readlink -f "$0")"); t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
cat > "$t/gh" <<'F'
#!/usr/bin/env bash
echo "$*" >> "$T/calls"
case "$1 $2" in
 "project item-list") if [[ -n ${BIG:-} ]]; then printf 'first\trzvdaniel/automaton\t7\tReady for agents\n'; sleep 0.2; for i in $(seq 1 6000); do printf 'x%s\trzvdaniel/automaton\t%s\tDone\n' "$i" "$((1000+i))"; done; else printf 'i1\trzvdaniel/automaton\t1\tReady for agents\ni2\trzvdaniel/automaton\t2\tReady for agents\ni3\trzvdaniel/automaton\t3\tReady for agents\ni4\trzvdaniel/automaton-apps\t4\tReady for agents\ni5\trzvdaniel/automaton-monster\t5\tReady for agents\n'; fi ;;
 "project view") echo PID ;;
 "project field-list") printf 'FID\tOPT\n' ;;
 "project item-edit") ;;
 "run list") [[ -n ${BUSY:-} ]] && echo 99 ;;
 "workflow run") ;;
 "issue view") case "$3" in 1) echo false ;; *) echo true ;; esac ;;
esac
F
chmod +x "$t/gh"; export T=$t AGENT_GH=$t/gh
out=$(bash "$d/agent-board.sh" pick)
[[ $out == "picked rzvdaniel/automaton#2" ]] || { echo "FAIL: $out"; exit 1; }
grep -q 'issue comment 1 ' "$t/calls" || { echo "FAIL: card without Done when not commented"; exit 1; }
grep -q 'workflow run agent-issue.yml .*repo=rzvdaniel/automaton -f number=2' "$t/calls" || { echo "FAIL: card 2 not dispatched"; exit 1; }
! grep -q 'label' "$t/calls" || { echo "FAIL: a label was read or written"; exit 1; }
! grep -q 'issue edit' "$t/calls" || { echo "FAIL: issue edited"; exit 1; }
: > "$t/calls"; out=$(BUSY=1 bash "$d/agent-board.sh" pick)
[[ $out == *"nothing to pick"* ]] && ! grep -q 'workflow run' "$t/calls" || { echo "FAIL: picked while a run is in flight: $out"; exit 1; }
# move must succeed when the card is first in a long list (gh gets SIGPIPE if awk exits early, #1941)
BIG=1 bash "$d/agent-board.sh" move rzvdaniel/automaton 7 Done || { echo "FAIL: move exited $? for a card first in a long list"; exit 1; }
grep -q 'item-edit --id first ' "$t/calls" || { echo "FAIL: card not moved"; exit 1; }
# kick (#1953): success on first try, retries then comment on final failure, no-op when unconfigured
cat > "$t/curl" <<'F'
#!/usr/bin/env bash
cat > /dev/null; echo "curl $*" >> "$T/calls"; printf '%s' "${FAKE_CODE:-200}"
F
chmod +x "$t/curl"; export AGENT_CURL=$t/curl AGENT_PICKUP_URL=http://x AGENT_PICKUP_APP_ID=app1 AGENT_PICKUP_KEY=secretkey AGENT_PICKUP_DELAY=0
unset GITHUB_RUN_ID
: > "$t/calls"; bash "$d/agent-board.sh" kick r/x 9 >/dev/null
grep -q 'actions/pick/executions' "$t/calls" || { echo "FAIL: kick did not call the API"; exit 1; }
grep -q -- '-d {"input":{}}' "$t/calls" || { echo "FAIL: kick body without a run id"; exit 1; }
: > "$t/calls"; GITHUB_RUN_ID=77 bash "$d/agent-board.sh" kick r/x 9 >/dev/null
grep -q -- '-d {"input":{"ignore_run":"77"}}' "$t/calls" || { echo "FAIL: kick body with a run id"; exit 1; }
! grep -q 'secretkey' "$t/calls" || { echo "FAIL: key on the command line"; exit 1; }
! grep -q 'issue comment' "$t/calls" || { echo "FAIL: comment on success"; exit 1; }
: > "$t/calls"; FAKE_CODE=500 bash "$d/agent-board.sh" kick r/x 9 >/dev/null 2>&1 || { echo "FAIL: kick failure must not fail the caller"; exit 1; }
[[ $(grep -c '^curl' "$t/calls") == 3 ]] || { echo "FAIL: expected 3 tries"; exit 1; }
grep -q 'issue comment 9 -R r/x' "$t/calls" || { echo "FAIL: no failure comment"; exit 1; }
: > "$t/calls"; bash "$d/agent-board.sh" move rzvdaniel/automaton 1 "Ready for agents" >/dev/null
grep -q '^curl' "$t/calls" || { echo "FAIL: move to Ready did not kick"; exit 1; }
: > "$t/calls"; bash "$d/agent-board.sh" move rzvdaniel/automaton 1 Verify >/dev/null
! grep -q '^curl' "$t/calls" || { echo "FAIL: move to Verify kicked"; exit 1; }
: > "$t/calls"; AGENT_PICKUP_KEY= bash "$d/agent-board.sh" kick >/dev/null 2>&1; ! grep -q '^curl' "$t/calls" || { echo "FAIL: unconfigured kick called API"; exit 1; }
echo "ok"
