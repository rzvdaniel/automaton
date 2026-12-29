#!/usr/bin/env bash
# test-server-lock.sh shared|exclusive <command...>: agent runs share the test server, an upgrade or a verification has it alone (#2793).
set -euo pipefail
mode=${1:-}; shift || true
case $mode in
  shared) busy="a test server upgrade or a release verification" ;;
  exclusive) busy="the running agents, an upgrade or a release verification" ;;
  *) echo "usage: test-server-lock.sh shared|exclusive <command...>" >&2; exit 2 ;;
esac
[ $# -gt 0 ] || { echo "test-server-lock: no command" >&2; exit 2; }
lock=${TEST_SERVER_LOCK:-${AGENT_WORK_ROOT:-$HOME/agent-work}.test-server}
mkdir -p "$(dirname "$lock")"
exec 6> "$lock.turn" 7> "$lock.lock"
take() { flock -n "$@" || { echo "test-server-lock: waiting for $busy to finish" >&2; flock "$@"; }; }
# A waiter keeps its turn until it has the lock: that is what puts new runs behind a waiting upgrade.
take -x 6
take "--$mode" 7
exec 6>&-
rc=0
# The command does not inherit the lock: a server it leaves running would keep it.
TEST_SERVER_LOCK_HELD=$mode "$@" 7>&- || rc=$?
exit "$rc"
