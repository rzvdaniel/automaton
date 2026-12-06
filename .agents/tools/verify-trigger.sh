#!/usr/bin/env bash
# Decide whether a release verification run must start (issue #1800). Runs on the test server's agent runner.
#   verify-trigger.sh check   prints "run <version>" when the installed test-server version has not been verified yet;
#                             otherwise "skip: <reason>". Always exits 0. Issues close at merge, so the board's Verify
#                             column is no signal; the verifier takes its issues from the release's PRs.
#   verify-trigger.sh done [v] records version v (default: the installed one) as verified (called when a run starts, so a failed run is not retried every poll).
#                             Exits 3 without changing anything when v is already recorded: runs triggered together all
#                             passed "check" before any recorded it, so only the first one may go on.
#   verify-trigger.sh limit <log> forgets the recorded version and remembers the reset time when the agent log shows a usage limit
#                             ("You've hit your 5-hour limit · resets 6:50pm (UTC)"), so the first poll after it retries (#2149). Exits 1 for any other log.
#   verify-trigger.sh waiting prints the reset time (epoch seconds) while a usage limit is being waited out; prints nothing otherwise
#   verify-trigger.sh reset   forgets the recorded version, so the next poll (or a manual dispatch) verifies it again
# Env: AGENT_GH (gh), AGENT_BOARD (default rzvdaniel/17), VERIFY_VERSION_FILE (/opt/automaton-server/version),
#      VERIFY_STATE_FILE (~/.local/state/automaton/verified-version), VERIFY_NOW (epoch seconds, for tests).
set -euo pipefail
GH=${AGENT_GH:-gh}
BOARD=${AGENT_BOARD:-rzvdaniel/17}
VF=${VERIFY_VERSION_FILE:-/opt/automaton-server/version}
SF=${VERIFY_STATE_FILE:-$HOME/.local/state/automaton/verified-version}
LF=$SF.limit
now=${VERIFY_NOW:-$(date +%s)}
waiting_until() { local u; u=$(cat "$LF" 2>/dev/null || true); [[ $u =~ ^[0-9]+$ && $u -gt $now ]] && echo "$u"; return 0; }
installed=$( (tr -d "[:space:]" < "$VF") 2>/dev/null || true)
case ${1:-} in
  check)
    [[ -n $installed ]] || { echo "skip: no installed version in $VF"; exit 0; }
    until=$(waiting_until)
    [[ -z $until ]] || { echo "skip: waiting for the usage limit to reset at $(date -u -d "@$until" '+%H:%M UTC')"; exit 0; }
    [[ $installed != "$(cat "$SF" 2>/dev/null || true)" ]] || { echo "skip: $installed already verified"; exit 0; }
    echo "run $installed" ;;
  done)
    installed=${2:-$installed}
    [[ -n $installed ]] || { echo "no installed version" >&2; exit 1; }
    mkdir -p "$(dirname "$SF")"
    # The lock makes the test and the write one step, so two runs cannot both claim the version.
    exec 9> "$SF.lock"; flock 9
    [[ $installed != "$(cat "$SF" 2>/dev/null || true)" ]] || { echo "skip: $installed already claimed"; exit 3; }
    echo "$installed" > "$SF" ;;
  limit)
    line=$(grep -iE "hit your .*limit" "${2:?log file}" 2>/dev/null | tail -n 1 || true)
    [[ -n $line ]] || exit 1
    at=
    if [[ $line =~ resets[[:space:]]+([0-9]{1,2}(:[0-9]{2})?[ap]m)[[:space:]]*\(([A-Za-z_/+-]+)\) ]]; then
      at=$(date -d "$(date -u -d "@$now" +%F) ${BASH_REMATCH[1]} ${BASH_REMATCH[3]}" +%s 2>/dev/null || true) # the day of $now, so a faked clock works
      [[ -z $at || $at -gt $now ]] || at=$((at + 86400))
    fi
    [[ -n $at ]] || at=$((now + 3600))
    mkdir -p "$(dirname "$SF")"
    echo "$at" > "$LF"; rm -f "$SF"; echo "limit $at" ;;
  waiting) waiting_until ;;
  reset) rm -f "$SF" "$LF" ;;
  *) echo "usage: verify-trigger.sh check|done|limit|waiting|reset" >&2; exit 2 ;;
esac
