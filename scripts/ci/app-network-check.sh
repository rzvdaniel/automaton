#!/usr/bin/env bash
# Runs ON the test server (piped over ssh by release-install-check.sh, #2698): apps on their own networks are
# apart from each other and from the Runner's port 8001, and the published CI app stays on an app network.
set -uo pipefail
RUN=ci-netcheck-$$
IMAGE=${IMAGE:-nginx:alpine}
fail=0
bad() { echo "FAIL: $1"; fail=1; }
good() { echo "PASS: $1"; }
cleanup() { docker rm -f "$RUN-a" "$RUN-b" >/dev/null 2>&1; docker network rm "$RUN-a" "$RUN-b" >/dev/null 2>&1; }
trap cleanup EXIT

# 1. The real CI app runs on an automaton-app-* network, not the shared default one.
nets=$(docker ps --format '{{.Names}}' | while read -r n; do docker inspect -f '{{range $k,$_ := .NetworkSettings.Networks}}{{$k}} {{end}}' "$n"; done | tr ' ' '\n' | grep -c '^automaton-app-' || true)
[ "${nets:-0}" -gt 0 ] && good "a running app is on its own automaton-app-* network" || bad "no running container is on an automaton-app-* network"

# 2. Two apps on separate networks cannot reach each other or the Runner's port 8001 (host gateway).
docker network create "$RUN-a" >/dev/null && docker network create "$RUN-b" >/dev/null || { echo "cannot create networks"; exit 2; }
docker run -d --name "$RUN-a" --network "$RUN-a" "$IMAGE" >/dev/null || exit 2
docker run -d --name "$RUN-b" --network "$RUN-b" "$IMAGE" >/dev/null || exit 2
sleep 3
ip_b=$(docker inspect -f "{{(index .NetworkSettings.Networks \"$RUN-b\").IPAddress}}" "$RUN-b")
gw=$(docker network inspect -f '{{(index .IPAM.Config 0).Gateway}}' "$RUN-a")
docker exec "$RUN-a" wget -q -T 3 -O- "http://$ip_b/" >/dev/null 2>&1 && bad "app A reached app B by address" || good "app A cannot reach app B"
docker exec "$RUN-a" wget -q -T 3 -O- "http://$RUN-b/" >/dev/null 2>&1 && bad "app A reached app B by name" || good "app A cannot resolve app B"
docker exec "$RUN-a" wget -q -T 3 -O- "http://$gw:8001/" >/dev/null 2>&1 && bad "app A reached the Runner's port 8001" || good "app A cannot reach the Runner's port 8001"
exit "$fail"
