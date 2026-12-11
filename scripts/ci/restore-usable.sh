#!/usr/bin/env bash
# What a restored server must still do (automaton#1912). Runs on the restored server; the restore drill calls it over SSH.
#   restore-usable.sh prepare-sql <email> <password hash>         SQL that gives the restored account a known password and no second factor
#   restore-usable.sh two-factor-secrets                         the server's own command counts the enrolled secrets its keys can decrypt (counts only)
#   restore-usable.sh sign-in <api url> <email> <password file>   the CLI signs in as that restored account and whoami names it
#   restore-usable.sh runner <name>                              a new Runner enrolls on this server and shows as connected
# Environment: WAIT_ATTEMPTS (60) and WAIT_SECONDS (5) bound the wait for the Runner.
set -euo pipefail
export PATH="$HOME/.local/bin:$PATH"
fail() { printf '%s\n' "$*" >&2; exit 1; }
if [[ "${1:-}" == prepare-sql ]]; then
    email=${2:?email}; hash=${3:?password hash}
    account="\"UserId\" in (select \"Id\" from \"AspNetUsers\" where \"Email\" = '$email')"
    printf '%s\n' '\set ON_ERROR_STOP on' "update \"AspNetUsers\" set \"PasswordHash\" = '$hash', \"LockoutEnd\" = null, \"AccessFailedCount\" = 0 where \"Email\" = '$email';" \
        "delete from \"UserTwoFactors\" where $account;" \
        "delete from \"TwoFactorRecoveryCodes\" where $account;"
    exit 0
fi
if [[ "${1:-}" == two-factor-secrets ]]; then
    dir=${INSTALL_DIR:-/opt/automaton-server}
    compose=(docker compose --project-directory "$dir" --env-file "$dir/release.env" --env-file "$dir/.env" -f "$dir/compose.yaml")
    [[ -f "$dir/compose.override.yaml" ]] && compose+=(-f "$dir/compose.override.yaml")
    said=$(timeout "${SECRETS_TIMEOUT:-60}" "${compose[@]}" exec -T api dotnet Automaton.Api.dll check-two-factor-secrets 2>/dev/null </dev/null) && rc=0 || rc=$?
    line=$(grep -E '^two-factor secrets readable: [0-9]+ of [0-9]+$' <<< "$said" | tail -n 1 || true)
    if [[ -z "$line" ]]; then
        [[ $rc == 0 ]] && fail 'The two-factor secret check printed no count'
        echo 'skipped: this release has no check-two-factor-secrets command'
        exit 0
    fi
    echo "$line"
    [[ $rc == 0 ]] || fail "Two-factor secrets cannot be read after the restore: $line"
    exit 0
fi
command -v automaton >/dev/null || fail 'The automaton CLI is not installed on this server'

case "${1:-}" in
    sign-in)
        url=${2:?api url}; email=${3:?email}; pwfile=${4:?password file}
        if ! said=$(automaton login --server "$url" --email "$email" < "$pwfile" 2>&1); then
            [[ "$said" == *'did not return an access token'* ]] && fail 'Sign-in with a restored account failed: a second factor was requested'
            fail 'Sign-in with a restored account failed'
        fi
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
    *) fail 'Usage: restore-usable.sh prepare-sql <email> <password hash> | sign-in <api url> <email> <password file> | runner <name>' ;;
esac
