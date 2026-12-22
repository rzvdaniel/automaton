#!/usr/bin/env bash
# Prints the depth and the server parts of a release install check run as "name=value" lines for $GITHUB_OUTPUT.
# Env: SCHEDULE (cron of a scheduled run, else empty), MODE, DEPTH, WRONG_KEY (true: test the restore failure path).
set -euo pipefail
mode=${MODE:-all}; depth=${DEPTH:-quick}
case "${SCHEDULE:-}" in
    '17 22 * * 0') mode=fresh depth=quick ;;
    '0 2 * * 3') mode=all depth=full ;;
esac
if [[ "$mode" == all && "$depth" == quick && "${WRONG_KEY:-}" != true ]]; then
    parts='["upgrade","fresh"]'
else
    parts="[\"$mode\"]"
fi
printf 'depth=%s\nparts=%s\n' "$depth" "$parts"
