#!/usr/bin/env bash
# Turn off two-factor sign-in for one user when they lost their phone and recovery codes.
#
#   sudo bash /opt/automaton-server/reset-two-factor.sh <email> [--install-dir DIR]
#
# Runs `reset-two-factor <email>` in the API container once; it clears the user's two-factor, signs their other sessions
# out and writes an audit event. Nothing secret is read or printed. Exit status: 0 reset, 1 failed or unknown email, 2 usage.
set -uo pipefail

install_dir=/opt/automaton-server
email=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        --install-dir) install_dir=${2:-}; shift 2 || { echo "--install-dir needs a value" >&2; exit 2; } ;;
        -h|--help) sed -n '2,8p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        -*) echo "Unknown option: $1" >&2; exit 2 ;;
        *) if [[ -n "$email" ]]; then echo "Give exactly one email." >&2; exit 2; fi; email=$1; shift ;;
    esac
done
if [[ -z "$email" ]]; then echo "Usage: reset-two-factor.sh <email> [--install-dir DIR]" >&2; exit 2; fi

compose=(docker compose --project-directory "$install_dir" --env-file "$install_dir/release.env" --env-file "$install_dir/.env" -f "$install_dir/compose.yaml")
if [[ -f "$install_dir/compose.override.yaml" ]]; then
    compose+=(-f "$install_dir/compose.override.yaml")
fi

"${compose[@]}" exec -T api dotnet Automaton.Api.dll reset-two-factor "$email"
