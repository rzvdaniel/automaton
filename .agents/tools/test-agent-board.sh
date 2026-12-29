#!/usr/bin/env bash
# Offline test of agent-board.sh with a fake gh. Run: bash .agents/tools/test-agent-board.sh
set -euo pipefail
d=$(dirname "$(readlink -f "$0")"); t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
cat > "$t/gh" <<'F'
#!/usr/bin/env bash
echo "$*" >> "$T/calls"
case "$1 $2" in
 "project item-list") printf 'first\trzvdaniel/automaton\t7\tInbox\n'; sleep 0.2; for i in $(seq 1 6000); do printf 'x%s\trzvdaniel/automaton\t%s\tDone\n' "$i" "$((1000+i))"; done ;;
 "project item-add") echo added ;;
 "project view") echo PID ;;
 "project field-list") printf 'FID\tOPT\n' ;;
esac
F
chmod +x "$t/gh"; export T=$t AGENT_GH=$t/gh
# move must succeed when the card is first in a long list (gh gets SIGPIPE if awk exits early, #1941)
bash "$d/agent-board.sh" move rzvdaniel/automaton 7 "Ready for agents" || { echo "FAIL: move exited $? for a card first in a long list"; exit 1; }
grep -q 'item-edit --id first ' "$t/calls" || { echo "FAIL: card not moved"; exit 1; }
! grep -qE 'workflow run|issue comment' "$t/calls" || { echo "FAIL: moving a card started something"; exit 1; }
if bash "$d/agent-board.sh" move rzvdaniel/automaton 8 Inbox 2>/dev/null; then echo "FAIL: a missing card was moved without --add"; exit 1; fi
! grep -q 'item-add' "$t/calls" || { echo "FAIL: a card was added without --add"; exit 1; }
bash "$d/agent-board.sh" move rzvdaniel/automaton 8 Inbox --add || { echo "FAIL: --add exited $?"; exit 1; }
grep -q 'item-add 17 --owner rzvdaniel --url https://github.com/rzvdaniel/automaton/issues/8 ' "$t/calls" || { echo "FAIL: missing card not added"; exit 1; }
grep -q 'item-edit --id added ' "$t/calls" || { echo "FAIL: added card not moved by its returned id"; exit 1; }
! grep -q 'Ready for agents' "$d/../jobs/verify-release.md" || { echo "FAIL: the release check sends failed cards to Ready for agents"; exit 1; }
for gone in pick kick; do
  if bash "$d/agent-board.sh" "$gone" >/dev/null 2>&1; then echo "FAIL: $gone still works"; exit 1; fi
done
echo "ok"
