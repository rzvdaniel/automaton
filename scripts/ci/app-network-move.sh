#!/usr/bin/env bash
# Runs on a test server with a signed-in CLI: "prepare" before an update puts apps on Docker's shared network, as an older Runner did; "verify" after it proves they moved (#2692).
set -euo pipefail
export PATH="$HOME/.local/bin:$PATH"
dir="$HOME/network-move"; cli=${AUTOMATON_CLI:-automaton}
runner() { docker ps -q --filter name=automaton-self-hosted | head -n1; }
app_id() { "$cli" apps | awk -F'\t' -v name="$1" '$2 == name { print $1 }'; }
code() { curl -s -m 20 -o /dev/null -w '%{http_code}' "$1" || true; }
opens() { for _ in $(seq 1 36); do [[ "$(code "$1")" == 200 ]] && return 0; sleep 5; done; echo "FAIL: $1 answers $(code "$1")" >&2; return 1; }
on_shared() {
    { docker ps -q --filter label=com.automaton.runtime-kind=generic; docker ps -q --filter label=automaton.resource=machine-static-server; } | xargs -r docker inspect -f '{{.Name}} {{len .HostConfig.PortBindings}} {{range $n, $_ := .NetworkSettings.Networks}}{{$n}} {{end}}' | awk '$2 > 0 || / bridge /'
}

deploy() { # deploy FOLDER SLUG: deploys and publishes the project, and keeps its address
    cd "$dir/$1"
    "$cli" deploy --non-interactive </dev/null
    local out; out=$(timeout 600 "$cli" publish --yes --slug "$2-$RANDOM" </dev/null)
    grep -oE 'https://[^ ]+' <<< "$out" | tail -n1 > "$dir/$1.url"
    opens "$(cat "$dir/$1.url")"
}

node_app() { # node_app FOLDER NAME: an app that keeps the first text it is given
    mkdir "$dir/$1" && cd "$dir/$1"
    "$cli" new "$2" --template node </dev/null
    cat > server.mjs <<'JS'
import { createServer } from 'node:http';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
const file = `${process.env.AUTOMATON_APP_DATA_DIR}/first`;
createServer((request, response) => {
  if (request.url.startsWith('/keep/') && !existsSync(file)) writeFileSync(file, request.url.slice(6));
  response.end(existsSync(file) ? readFileSync(file) : 'empty');
}).listen(Number(process.env.AUTOMATON_PORT), '0.0.0.0');
JS
}

case "${1:-}" in
prepare)
    rm -rf "$dir" && mkdir "$dir"
    docker exec "$(runner)" touch /app/config/app-networks-off
    docker ps -aq --filter label=automaton.resource=machine-static-server | xargs -r docker rm -f >/dev/null
    node_app one 'CI Move One'; node_app two 'CI Move Two'
    mkdir "$dir/static" && cd "$dir/static" && "$cli" new 'CI Move Static' --template static </dev/null
    printf '%s\n' 'services:' '  web:' '    image: busybox:stable' '    command: ["sh", "-c", "test -s /data/index.html || cat /proc/sys/kernel/random/uuid > /data/index.html; exec httpd -f -p 8080 -h /data"]' '    ports:' '      - "8080"' '    volumes:' '      - data:/data' 'volumes:' '  data:' > "$dir/compose.yaml"
    "$cli" import-compose "$dir/compose.yaml" --out "$dir/compose" --name 'CI Move Compose' </dev/null
    cd "$dir/compose" && "$cli" create </dev/null
    for app in one two static compose; do
        deploy "$app" "ci-move-$app" > "$dir/$app.log" 2>&1 || { echo "FAIL: $app" >&2; tail -n 30 "$dir/$app.log" >&2; exit 1; }
    done
    curl -fsS "$(cat "$dir/one.url")/keep/before-the-update"; echo
    curl -fsS "$(cat "$dir/compose.url")" > "$dir/compose.data"; test -s "$dir/compose.data"
    old=$(on_shared); echo "$old"
    [[ $(wc -l <<< "$old") -ge 4 ]] || { echo 'FAIL: the apps are not on the shared network before the update' >&2; exit 1; }
    ;;
verify)
    docker exec "$(runner)" rm -f /app/config/app-networks-off
    docker restart "$(runner)" >/dev/null
    for _ in $(seq 1 96); do [[ -z "$(on_shared)" ]] && break; sleep 5; done
    left=$(on_shared)
    [[ -z "$left" ]] || { echo "FAIL: still on the shared network: $left" >&2; "$cli" apps >&2; docker logs --tail 60 "$(runner)" 2>&1 | grep -i 'network' >&2; exit 1; }
    echo 'PASS: no app container is on the shared network or publishes a port'
    for app in one two static compose; do opens "$(cat "$dir/$app.url")"; done
    echo 'PASS: every app opens after its move'
    [[ "$(curl -fsS "$(cat "$dir/one.url")")" == before-the-update ]] || { echo 'FAIL: the app lost its data' >&2; exit 1; }
    compose_data() { [[ "$(curl -fsS "$(cat "$dir/compose.url")")" == "$(cat "$dir/compose.data")" ]] || { echo "FAIL: $1, the Compose app lost its data" >&2; exit 1; }; }
    compose_data 'after the move'
    echo 'PASS: the moved apps have their data'
    (cd "$dir/compose" && "$cli" deploy --non-interactive </dev/null >"$dir/compose.log" 2>&1) || { tail -n 30 "$dir/compose.log" >&2; exit 1; }
    opens "$(cat "$dir/compose.url")"
    compose_data 'after a deploy'
    echo 'PASS: a Compose app deploys and opens on its own network, with its data'
    echo "$(app_id 'CI Move One') $(app_id 'CI Move Two')" > "$dir/ids"
    ;;
remove)
    for app in one two static compose; do (cd "$dir/$app" && "$cli" delete --yes </dev/null); done
    rm -rf "$dir"
    ;;
*) echo 'usage: app-network-move.sh prepare|verify|remove' >&2; exit 2 ;;
esac
