#!/usr/bin/env bash
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
bundle="$work/bundle" config_dir="$work/config"
mkdir -p "$bundle" "$config_dir/dynamic"
cp "$repo/docker/install/configure.py" "$bundle/"
cat > "$work/compose.yaml" <<'Y'
name: studio-side-by-side-test
services:
  studio:
    image: ${IMAGE}
    command: ['sh', '-c', 'echo ${PAGE} > /usr/share/nginx/html/index.html; ${START}']
  api:
    image: ${IMAGE}
    command: ['sh', '-c', 'echo ${PAGE} > /usr/share/nginx/html/index.html; ${START}']
    healthcheck: {test: ['CMD', 'wget', '-qO-', 'http://127.0.0.1/'], interval: 1s}
    restart: unless-stopped
  traefik:
    image: traefik:v3
    command: ['--providers.file.directory=/dynamic', '--entrypoints.web.address=:80', '--entrypoints.websecure.address=:443']
    ports: ['127.0.0.1:18098:80', '127.0.0.1:18099:443']
    volumes: ['./config/dynamic:/dynamic:ro']
Y
cat > "$config_dir/dynamic/installation.yml" <<'Y'
http:
  routers: {studio: {rule: 'PathPrefix(`/`)', service: pages}, api: {rule: 'Host(`api.test`)', service: api, priority: 1000}}
  services: {pages: {loadBalancer: {servers: [{url: 'http://studio:80'}]}}, api: {loadBalancer: {servers: [{url: 'http://api:80'}]}}}
Y
cp "$config_dir/dynamic/installation.yml" "$work/edge"
export IMAGE=nginx:1.31-alpine-slim PAGE=old START="exec nginx -g 'daemon off;'"
new_compose=(docker compose --project-directory "$work" -f "$work/compose.yaml")
trap '"${new_compose[@]}" down -v >/dev/null 2>&1; rm -rf "$work"' EXIT
traefik_reload_seconds=5
compose_project=studio-side-by-side-test
source <(grep -E '^(point_service|container_name|reached_through_api)\(\)' "$repo/scripts/update-automaton.sh"; for name in own_containers roll_studio roll_api drop_new_api wait_for_new_api open_tunnels_to_new_api; do sed -n "/^$name() {/,/^}/p" "$repo/scripts/update-automaton.sh"; done)
"${new_compose[@]}" up -d --wait
curl -fsS --retry 20 --retry-delay 1 --retry-all-errors http://127.0.0.1:18098/ >/dev/null
site=studio.test service=studio backup=$work
ask() {
    while [[ ! -e "$work/stop" ]]; do curl -fsS -m 5 -H "Host: $site" http://127.0.0.1:18098/ 2>/dev/null || echo failed; sleep 0.05; done | sort | uniq -c > "$work/answers"
}
check() { # check <name> <exit code of roll_studio> <pages that must have answered>
    local name=$1 expected=$2 code=0 page; shift 2
    rm -f "$work/stop"; ask & local asking=$!
    "roll_$service" || code=$?
    sleep 2; touch "$work/stop"; wait "$asking"
    echo "$name: $(tr -s ' \n' ' ' < "$work/answers")"
    [[ "$code" == "$expected" ]] || { echo "FAIL $name: exit $code"; exit 1; }
    ! grep -q failed "$work/answers" || { echo "FAIL $name: a request was not answered"; exit 1; }
    for page in "$@"; do grep -qw "$page" "$work/answers" || { echo "FAIL $name: $page never answered"; exit 1; }; done
    [[ "$("${new_compose[@]}" ps -aq "$service" | wc -l)" == 1 ]] || { echo "FAIL $name: not one container"; exit 1; }
    cmp "$work/edge" "$config_dir/dynamic/installation.yml"
}
PAGE=new check 'healthy' 0 old new
PAGE=broken START='exit 1' check 'broken' 1 new
[[ "$(curl -fsS http://127.0.0.1:18098/)" == new ]]
site=api.test service=api
public_checks_pass() { [[ "$(curl -fsS -H 'Host: api.test' http://127.0.0.1:18098/)" == "$PAGE" ]] && ! $refuse; }
roll_api_and_finish() {
    old_api=$("${new_compose[@]}" ps -q api)
    if roll_api; then docker stop "$old_api" >/dev/null; docker rm "$old_api" >/dev/null; point_service api api; else drop_new_api; return 1; fi
}
service_roll=$(declare -f check); eval "${service_roll/\"roll_\$service\"/roll_api_and_finish}"
refuse=false
PAGE=next START="exec nginx -g 'daemon off;'" check 'API healthy' 0 old next
PAGE=broken START='exit 1' check 'API broken' 1 next
refuse=true
PAGE=refused START="exec nginx -g 'daemon off;'" check 'API refused after the switch' 1 next refused
refuse=false
echo 'path: /runtime-tunnel/' > "$config_dir/dynamic/managed-runtime-routes.yml"
tunnel() { curl -ksS -m 5 "$@" https://127.0.0.1:18099/api/gateway-tunnel/connect; }
ask_api() {
    [[ "$3" == /open ]] || return 0
    [[ "$(tunnel -H 'X-Automaton-Leaving-Api: old')" == tunnel && "$(tunnel)" != tunnel ]] && touch "$work/reached"
}
PAGE=moved START='mkdir -p /srv/api/gateway-tunnel; printf tunnel > /srv/api/gateway-tunnel/connect; echo "server { listen 8080; root /srv; }" > /etc/nginx/conf.d/next.conf; exec nginx -g "daemon off;"' \
    check 'tunnels before visitors' 0 next moved
[[ -e "$work/reached" && ! -e "$config_dir/dynamic/next-api.yml" ]] || { echo 'FAIL: the new API was not reached before the switch'; exit 1; }
echo 'OK studio-side-by-side'
