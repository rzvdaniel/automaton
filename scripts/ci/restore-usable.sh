#!/usr/bin/env bash
# What a restored server must still do (automaton#1912). Runs on the restored server; the restore drill calls it over SSH.
#   restore-usable.sh sign-in <api url> <email> <password file>   the CLI signs in as that restored account and whoami names it
#   restore-usable.sh runner <name>                              a new Runner enrolls on this server and shows as connected
# Environment: WAIT_ATTEMPTS (60) and WAIT_SECONDS (5) bound the wait for the Runner.
set -euo pipefail
export PATH="$HOME/.local/bin:$PATH"
fail() { printf '%s\n' "$*" >&2; exit 1; }
command -v automaton >/dev/null || fail 'The automaton CLI is not installed on this server'

case "${1:-}" in
    sign-in)
        url=${2:?api url}; email=${3:?email}; pwfile=${4:?password file}
        automaton login --server "$url" --email "$email" < "$pwfile" >/dev/null || fail 'Sign-in with a restored account failed'
        automaton whoami | grep -qF "$email" || fail 'whoami does not name the restored account'
        ;;
    runner)
        name=${2:?runner name}
        automaton runners install --name "$name" --local --yes >/dev/null || fail "Enrolling Runner $name on the restored server failed"
        for _ in $(seq 1 "${WAIT_ATTEMPTS:-60}"); do
            automaton runners | grep -w -- "$name" | grep -qw connected && exit 0
            sleep "${WAIT_SECONDS:-5}"
        done
        fail "Runner $name did not connect to the restored server"
        ;;
    *) fail 'Usage: restore-usable.sh sign-in <api url> <email> <password file> | runner <name>' ;;
esac
