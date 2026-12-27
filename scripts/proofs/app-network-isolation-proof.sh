#!/usr/bin/env bash
# Proof for #2437 (part of #1718): one Docker network per app keeps apps apart while the front door,
# health checks and outbound access still work. Throwaway containers and networks only; no firewall changes.
set -uo pipefail

IMAGE=${IMAGE:-nginx:alpine}
OUTBOUND_URL=${OUTBOUND_URL:-https://github.com}
RUN=e2e-netiso-$(date +%s)
NET_A=$RUN-a
NET_B=$RUN-b
NET_C=$RUN-c
FRONT=$RUN-front
WORK=$(mktemp -d)
fail=0

check() { if [ "$2" = ok ]; then echo "PASS: $1"; else echo "FAIL: $1"; fail=1; fi; }
ok_if() { local name=$1; shift; if "$@" >/dev/null 2>&1; then check "$name" ok; else check "$name" bad; fi; }
bad_if() { local name=$1; shift; if "$@" >/dev/null 2>&1; then check "$name" bad; else check "$name" ok; fi; }
probe() { docker exec "$1" wget -q -T 3 -O- "$2"; }

cleanup() {
  echo "== cleanup"
  docker rm -f "$RUN-single" "$RUN-single-pub" "$FRONT" >/dev/null 2>&1
  (cd "$WORK" && docker compose -p "$RUN-compose" -f compose.yml down -v >/dev/null 2>&1)
  docker network rm "$NET_A" "$NET_B" "$NET_C" >/dev/null 2>&1
  rm -rf "$WORK"
  docker ps -a --format '{{.Names}}' | grep -c "^$RUN" | sed 's/^/leftover containers: /'
  docker network ls --format '{{.Name}}' | grep -c "^$RUN" | sed 's/^/leftover networks: /'
}
trap cleanup EXIT

free_port() { python3 -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])'; }
ip_in() { docker inspect -f "{{(index .NetworkSettings.Networks \"$2\").IPAddress}}" "$1"; }
gw_of() { docker network inspect -f '{{(index .IPAM.Config 0).Gateway}}' "$1"; }

echo "== setup: one network per app (single-container app A, Compose app B with two services, plain app C)"
docker network create "$NET_A" >/dev/null && docker network create "$NET_B" >/dev/null && docker network create "$NET_C" >/dev/null || exit 2
PORT_A=$(free_port); PORT_C=$(free_port)

docker run -d --name "$RUN-single" --network "$NET_A" -p "127.0.0.1:$PORT_A:80" \
  --health-cmd 'wget -q -O- http://127.0.0.1/ || exit 1' --health-interval 2s "$IMAGE" >/dev/null || exit 2
docker run -d --name "$RUN-single-pub" --network "$NET_C" -p "0.0.0.0:$PORT_C:80" "$IMAGE" >/dev/null || exit 2

cat >"$WORK/compose.yml" <<COMPOSE
name: $RUN-compose
services:
  web:
    image: $IMAGE
    container_name: $RUN-compose-web
    healthcheck: { test: ["CMD-SHELL", "wget -q -O- http://127.0.0.1/ || exit 1"], interval: 2s }
    networks: [app]
  worker:
    image: $IMAGE
    container_name: $RUN-compose-worker
    networks: [app]
networks:
  app:
    name: $NET_B
    external: true
COMPOSE
(cd "$WORK" && docker compose -f compose.yml up -d >/dev/null 2>&1) || { echo "compose up failed"; exit 2; }

echo "== front door: one proxy container joined to every app network, routing by app name"
docker run -d --name "$FRONT" --network "$NET_A" -p "127.0.0.1:$(free_port):80" "$IMAGE" >/dev/null || exit 2
docker network connect "$NET_B" "$FRONT"
cat >"$WORK/front.conf" <<CONF
server {
  listen 80;
  location /a/ { proxy_pass http://$RUN-single/; }
  location /b/ { proxy_pass http://$RUN-compose-web/; }
}
CONF
docker cp "$WORK/front.conf" "$FRONT:/etc/nginx/conf.d/default.conf" && docker exec "$FRONT" nginx -s reload >/dev/null 2>&1
sleep 5

IP_A=$(ip_in "$RUN-single" "$NET_A"); IP_B=$(ip_in "$RUN-compose-web" "$NET_B")
GW_A=$(gw_of "$NET_A"); GW_B=$(gw_of "$NET_B"); GW_C=$(gw_of "$NET_C")

echo "== front door and health"
ok_if "front door reaches single-container app" probe "$FRONT" http://127.0.0.1/a/
ok_if "front door reaches Compose app" probe "$FRONT" http://127.0.0.1/b/
check "single-container health check is healthy" "$([ "$(docker inspect -f '{{.State.Health.Status}}' "$RUN-single")" = healthy ] && echo ok)"
check "Compose health check is healthy" "$([ "$(docker inspect -f '{{.State.Health.Status}}' "$RUN-compose-web")" = healthy ] && echo ok)"
ok_if "host reaches app through its published loopback port" curl -sf -m 3 "http://127.0.0.1:$PORT_A/"

echo "== inside one app"
ok_if "Compose services reach each other by name" probe "$RUN-compose-worker" "http://$RUN-compose-web/"

echo "== outbound internet ($OUTBOUND_URL)"
ok_if "single-container app has outbound access" docker exec "$RUN-single" wget -q -T 5 --spider "$OUTBOUND_URL"
ok_if "Compose app has outbound access" docker exec "$RUN-compose-worker" wget -q -T 5 --spider "$OUTBOUND_URL"

echo "== app to app, by container address"
bad_if "single -> Compose web by IP ($IP_B)" probe "$RUN-single" "http://$IP_B/"
bad_if "Compose worker -> single by IP ($IP_A)" probe "$RUN-compose-worker" "http://$IP_A/"
bad_if "single -> Compose web by name" probe "$RUN-single" "http://$RUN-compose-web/"
bad_if "Compose worker -> single by name" probe "$RUN-compose-worker" "http://$RUN-single/"

echo "== app to app, by published port"
bad_if "Compose worker -> single's loopback-published port via network gateway ($GW_B:$PORT_A)" probe "$RUN-compose-worker" "http://$GW_B:$PORT_A/"
bad_if "Compose worker -> single's loopback-published port via own loopback" probe "$RUN-compose-worker" "http://127.0.0.1:$PORT_A/"
echo "== control: a port published on 0.0.0.0 is NOT protected by the network alone"
if probe "$RUN-compose-worker" "http://$GW_B:$PORT_C/" >/dev/null 2>&1; then
  echo "INFO: Compose worker reached $RUN-single-pub through 0.0.0.0:$PORT_C (needs publishing on loopback, or a DOCKER-USER rule that needs root)"
else
  echo "INFO: 0.0.0.0-published port was not reachable from another app on this host"
fi

echo
[ "$fail" = 0 ] && echo "RESULT: PASS" || echo "RESULT: FAIL"
exit "$fail"
