#!/usr/bin/env bash
# Turn company sign-in off for the whole server when the provider or its client secret is lost or broken.
#
#   sudo bash /opt/automaton-server/disable-company-sign-in.sh [--install-dir DIR]
#
# Runs `disable-company-sign-in` in the API container once; it removes the company sign-in settings and writes an audit
# event. Everyone can sign in with their password again. Nothing secret is read or printed. Exit status: 0 off or already off, 1 failed, 2 usage.
set -uo pipefail

install_dir=/opt/automaton-server
while [[ $# -gt 0 ]]; do
    case "$1" in
        --install-dir) install_dir=${2:-}; shift 2 || { echo "--install-dir needs a value" >&2; exit 2; } ;;
        -h|--help) sed -n '2,7p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "Usage: disable-company-sign-in.sh [--install-dir DIR]" >&2; exit 2 ;;
    esac
done

compose=(docker compose --project-directory "$install_dir" --env-file "$install_dir/release.env" --env-file "$install_dir/.env" -f "$install_dir/compose.yaml")
if [[ -f "$install_dir/compose.override.yaml" ]]; then
    compose+=(-f "$install_dir/compose.override.yaml")
fi

"${compose[@]}" exec -T api dotnet Automaton.Api.dll disable-company-sign-in
