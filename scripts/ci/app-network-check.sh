#!/usr/bin/env bash
# Runs as root on a throwaway server: app-network-check.sh APP_A APP_B LOGS_APP (app ids). Every "cannot reach" is paired with a "does answer" (#2698).
set -uo pipefail
a_id=${1:?app id A}; b_id=${2:?app id B}; logs_id=${3:-}
runner=${RUNNER_CONTAINER:-$(docker ps -q --filter name=automaton-self-hosted | head -n1)}
fail=0
verdict() { if [[ "$1" == yes ]]; then echo "PASS: $2"; else echo "FAIL: $2" >&2; fail=1; fi; }
container() { docker ps -q --filter "label=com.automaton.app-id=$1" | head -n1; }
networks() { docker inspect -f '{{range $name, $_ := .NetworkSettings.Networks}}{{$name}} {{end}}' "$1" | xargs; }
address() { docker inspect -f "{{with index .NetworkSettings.Networks \"$2\"}}{{.IPAddress}}{{end}}" "$1"; }
port() { docker inspect -f '{{index .Config.Labels "automaton.container-port"}}' "$1"; }
inside() { local pid; pid=$(docker inspect -f '{{.State.Pid}}' "$1"); shift; nsenter -t "$pid" -n "$@"; }
answers() { inside "$1" curl -s -o /dev/null --connect-timeout 3 -m 5 "$2" && echo yes || echo no; }
refused() { [[ "$(answers "$1" "$2")" == no ]] && echo yes || echo no; }

a=$(container "$a_id"); b=$(container "$b_id")
[[ -n "$a" && -n "$b" && -n "$runner" ]] || { echo "FAIL: no running container for app A ($a), app B ($b) or the Runner ($runner)" >&2; exit 1; }
net_a=$(networks "$a"); net_b=$(networks "$b")
[[ "$net_a" =~ ^automaton-workload-[0-9a-f]+$ && "$net_b" =~ ^automaton-workload-[0-9a-f]+$ && "$net_a" != "$net_b" ]] && own=yes || own=no
verdict "$own" "each app is only on its own network ($net_a, $net_b)"
[[ "$own" == yes ]] || exit 1
[[ -z "$(docker port "$a")$(docker port "$b")" ]] && closed=yes || closed=no
verdict "$closed" 'neither app publishes a port on the machine'

url_a="http://$(address "$a" "$net_a"):$(port "$a")/"; url_b="http://$(address "$b" "$net_b"):$(port "$b")/"
verdict "$(answers "$a" "$url_a")" "app A answers at $url_a on its own network"
verdict "$(answers "$b" "$url_b")" "app B answers at $url_b on its own network"
verdict "$(refused "$a" "$url_b")" 'app A cannot reach app B'
verdict "$(refused "$b" "$url_a")" 'app B cannot reach app A'

verdict "$(answers "$runner" http://127.0.0.1:8001/)" "the Runner's inner service answers inside the Runner"
runner_ip=$(address "$runner" "$net_a")
[[ -n "$runner_ip" ]] && joined=yes || joined=no
verdict "$joined" "the Runner is on app A's network"
own_gateways=$(docker inspect -f '{{range $name, $n := .NetworkSettings.Networks}}{{$name}} {{$n.Gateway}}{{println}}{{end}}' "$runner" | awk '$1 !~ /^automaton-(workload|static)-/ {print $2}')
route=$(inside "$runner" ip route show default | awk '{print $3; exit}')
[[ -n "$route" ]] && grep -qxF "$route" <<< "$own_gateways" && kept=yes || kept=no
verdict "$kept" "the Runner still reaches the internet through its own network ($route)"
[[ "$joined" == yes ]] && verdict "$(refused "$a" "http://$runner_ip:8001/")" "app A cannot reach the Runner's inner service"

if [[ -n "$logs_id" ]]; then
    for _ in $(seq 1 36); do logs=$(container "$logs_id"); [[ -n "$logs" ]] && break; sleep 5; done
    [[ -n "$logs" ]] || { echo 'FAIL: the logs app is not running' >&2; exit 1; }
    net_logs=$(networks "$logs")
    [[ "$net_logs" == automaton-workload-* ]] && own=yes || own=no
    verdict "$own" "the logs app is on its own network ($net_logs)"
    lines() {
        curl -s -m 5 "http://$(address "$logs" "${net_logs%% *}"):$(port "$logs")/select/logsql/query" \
            --data-urlencode "query=_time:1h \"service.name\":\"$1\" | stats count() c" | grep -oE '[0-9]+' | head -n1
    }
    for service in automaton-api automaton-worker automaton-runner; do
        count=0
        for i in $(seq 1 72); do
            count=$(lines "$service"); [[ "${count:-0}" -gt 0 ]] && break
            # A quiet Runner logs nothing; losing the API for a moment makes it write a line.
            if [[ "$service" == automaton-runner && $((i % 12)) == 1 ]]; then
                since=$(date -u +%Y-%m-%dT%H:%M:%SZ)
                docker restart "$(docker ps -q --filter label=com.docker.compose.service=api | head -n1)" >/dev/null
                for _ in $(seq 1 30); do docker logs --since "$since" "$runner" 2>&1 | grep -q 'Reconnected to server' && break; sleep 3; done
            fi
            sleep 5
        done
        [[ "${count:-0}" -gt 0 ]] && arrived=yes || arrived=no
        verdict "$arrived" "the logs app has ${count:-0} lines from $service"
    done
fi
exit "$fail"
