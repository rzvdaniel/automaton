#!/usr/bin/env bash
# Runs on the test server (piped over ssh): args are two deployed app ids; checks their real containers (#2698).
set -uo pipefail
A_ID=${1:?app id A}; B_ID=${2:?app id B}
fail=0
bad() { echo "FAIL: $1"; fail=1; }
good() { echo "PASS: $1"; }
cid() { docker ps -q --filter "label=com.automaton.app-id=$1" | head -n1; }
nets() { docker inspect -f '{{range $k,$_ := .NetworkSettings.Networks}}{{$k}} {{end}}' "$1"; }
ca=$(cid "$A_ID"); cb=$(cid "$B_ID")
[ -n "$ca" ] && [ -n "$cb" ] || { echo "FAIL: no running container for app $A_ID or $B_ID"; exit 1; }
na=$(nets "$ca"); nb=$(nets "$cb")
case "$na$nb" in *automaton-app-*) good "apps run on $na and $nb";; *) bad "apps are not on automaton-app-* networks: $na / $nb";; esac
[ "$na" != "$nb" ] && good "the two apps are on different networks" || bad "both apps share the network $na"
net_b=${nb%% *}
ip_b=$(docker inspect -f "{{(index .NetworkSettings.Networks \"$net_b\").IPAddress}}" "$cb")
port=$(docker inspect -f '{{range $p,$_ := .Config.ExposedPorts}}{{$p}} {{end}}' "$cb" | tr ' ' '\n' | grep -m1 -o '^[0-9]*')
port=${port:-80}
gw=$(docker network inspect -f '{{(index .IPAM.Config 0).Gateway}}' "${na%% *}")
get() { docker exec "$1" sh -c "wget -q -T 3 -O- '$2' >/dev/null 2>&1 || curl -fs -m 3 '$2' >/dev/null 2>&1"; }
get "$cb" "http://127.0.0.1:$port/" && good "app B answers on its own port $port" || bad "app B does not answer on port $port, so the checks below prove nothing"
get "$ca" "http://$ip_b:$port/" && bad "app A reached app B by address" || good "app A cannot reach app B by address"
get "$ca" "http://$gw:8001/" && bad "app A reached the Runner's port 8001" || good "app A cannot reach the Runner's port 8001"
exit "$fail"
