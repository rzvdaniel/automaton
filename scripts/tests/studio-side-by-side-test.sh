#!/usr/bin/env bash
# Real Docker: Studio answers every request while the updater's roll_studio replaces it, also when the new one is broken.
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
  traefik:
    image: traefik:v3
    command: ['--providers.file.directory=/dynamic', '--entrypoints.web.address=:80']
    ports: ['127.0.0.1:18098:80']
    volumes: ['./config/dynamic:/dynamic:ro']
Y
cat > "$config_dir/dynamic/installation.yml" <<'Y'
http:
  routers: {studio: {rule: 'PathPrefix(`/`)', service: pages}}
  services: {pages: {loadBalancer: {servers: [{url: 'http://studio:80'}]}}}
Y
cp "$config_dir/dynamic/installation.yml" "$work/edge"
export IMAGE=nginx:1.29-alpine-slim PAGE=old START="exec nginx -g 'daemon off;'"
new_compose=(docker compose --project-directory "$work" -f "$work/compose.yaml")
trap '"${new_compose[@]}" down -v >/dev/null 2>&1; rm -rf "$work"' EXIT
traefik_reload_seconds=5
compose_project=studio-side-by-side-test
source <(grep -E '^(point_studio|container_name)\(\)' "$repo/scripts/update-automaton.sh"; sed -n '/^roll_studio() {/,/^}/p' "$repo/scripts/update-automaton.sh")
"${new_compose[@]}" up -d --wait
curl -fsS --retry 20 --retry-delay 1 --retry-all-errors http://127.0.0.1:18098/ >/dev/null
ask() {
    while [[ ! -e "$work/stop" ]]; do curl -fsS -m 5 http://127.0.0.1:18098/ 2>/dev/null || echo failed; sleep 0.05; done | sort | uniq -c > "$work/answers"
}
check() { # check <name> <exit code of roll_studio> <pages that must have answered>
    local name=$1 expected=$2 code=0 page; shift 2
    rm -f "$work/stop"; ask & local asking=$!
    roll_studio || code=$?
    sleep 2; touch "$work/stop"; wait "$asking"
    echo "$name: $(tr -s ' \n' ' ' < "$work/answers")"
    [[ "$code" == "$expected" ]] || { echo "FAIL $name: exit $code"; exit 1; }
    ! grep -q failed "$work/answers" || { echo "FAIL $name: a request was not answered"; exit 1; }
    for page in "$@"; do grep -qw "$page" "$work/answers" || { echo "FAIL $name: $page never answered"; exit 1; }; done
    [[ "$("${new_compose[@]}" ps -aq studio | wc -l)" == 1 ]] || { echo "FAIL $name: not one Studio"; exit 1; }
    cmp "$work/edge" "$config_dir/dynamic/installation.yml"
}
PAGE=new check 'healthy' 0 old new
PAGE=broken START='exit 1' check 'broken' 1 new
[[ "$(curl -fsS http://127.0.0.1:18098/)" == new ]]
echo 'OK studio-side-by-side'
