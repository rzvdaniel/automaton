#!/usr/bin/env bash
# By hand, never in the install check (#2735). Compares requests per second and the slowest 1% of answers
# for small and 1 MB answers: straight to a small web app, through the Runner, and through the API's tunnel
# (an extra machine's way). Also prints the CPU and memory of the Runner and the API containers, and the speed
# of a second app while the first is under load.
#
#   DIRECT_URL      the app straight (e.g. http://127.0.0.1:PORT)
#   RUNNER_URL      the same app through the Runner's gateway
#   TUNNEL_URL      the same app through the API and the Runner's tunnel
#   OTHER_URL       a second app behind the same Runner
#   Each URL serves /small.txt and /big.bin (1 MB). SECONDS_PER_RUN (default 20), WORKERS (default 16).
set -euo pipefail

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
seconds=${SECONDS_PER_RUN:-20}
workers=${WORKERS:-16}
: "${DIRECT_URL:?DIRECT_URL is required}" "${RUNNER_URL:?RUNNER_URL is required}"

measure() { python3 -I "$here/gateway-load-proof.py" "$1" "$seconds" "$workers"; }
row() { # row WAY BASE PATH
    local rps p99 failed
    read -r rps p99 failed < <(measure "$2$3")
    printf '| %s | %s | %s | %s ms | %s |\n' "$1" "$3" "$rps" "$p99" "$failed"
}

echo "| Way | Answer | Requests per second | Slowest 1% | Failed |"
echo "| --- | --- | --- | --- | --- |"
for path in /small.txt /big.bin; do
    row "straight to the app" "$DIRECT_URL" "$path"
    row "through the Runner" "$RUNNER_URL" "$path"
    [[ -z "${TUNNEL_URL:-}" ]] || row "through the API and the tunnel" "$TUNNEL_URL" "$path"
done

stats() { docker stats --no-stream --format '{{.Name}}: CPU {{.CPUPerc}}, memory {{.MemUsage}}' $(docker ps --format '{{.Names}}' | grep -iE 'runner|api' || true) 2>/dev/null || true; }

if [[ -n "${OTHER_URL:-}" ]]; then
    echo
    echo "Second app alone: $(measure "$OTHER_URL/small.txt")  (requests per second, slowest 1% in ms, failed)"
    python3 -I "$here/gateway-load-proof.py" "$RUNNER_URL/big.bin" "$seconds" "$workers" >/dev/null &
    load_pid=$!
    sleep 3
    echo "Second app while the first is under load: $(measure "$OTHER_URL/small.txt")"
    stats
    wait "$load_pid" || true
else
    echo
    stats
fi
