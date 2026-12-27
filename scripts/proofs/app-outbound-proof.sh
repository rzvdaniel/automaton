#!/usr/bin/env bash
# Proof for #2700 (part of #2693): which outside addresses an app contacts, and what a name allow list stops.
# Everything runs in a throwaway privileged Docker-in-Docker container with its own daemon, networks and firewall; the host's
# containers, networks and firewall are not touched. Needs outbound internet (example.com, example.org, 1.1.1.1).
set -u
here=$(cd "$(dirname "$0")" && pwd)
command -v docker >/dev/null && docker info >/dev/null 2>&1 || { echo 'needs Docker to start the throwaway container'; exit 2; }
ctr=automaton-outbound-proof-$$
snap() { { docker ps -aq | sort; echo --; docker network ls -q | sort; } | md5sum | cut -c1-12; }
fw() { if sudo -n iptables-save >/dev/null 2>&1; then { sudo -n iptables-save; sudo -n nft list ruleset 2>/dev/null; } | grep -v -e '^#' -e '^:' -e 'counter' | md5sum | cut -c1-12; else echo unchecked; fi; }
before=$(snap); fw_before=$(fw)
cleanup() { docker rm -f -v "$ctr" >/dev/null 2>&1; }
trap cleanup EXIT
docker run -d --privileged --name "$ctr" docker:dind >/dev/null || exit 2
for _ in $(seq 1 60); do docker exec "$ctr" docker info >/dev/null 2>&1 && break; sleep 1; done
docker exec "$ctr" docker info >/dev/null 2>&1 || { echo 'inner Docker did not start'; exit 2; }
docker exec "$ctr" apk add --no-cache bash python3 nftables iptables conntrack-tools coreutils grep >/dev/null || { echo 'apk add failed'; exit 2; }
(docker image inspect curlimages/curl >/dev/null 2>&1 || docker pull -q curlimages/curl >/dev/null) && docker save curlimages/curl | docker exec -i "$ctr" docker load >/dev/null || { echo 'could not load the sample app image'; exit 2; }
docker exec "$ctr" mkdir -p /proof
docker cp "$here/app-outbound-tools.py" "$ctr:/proof/app-outbound-tools.py"
docker cp "$here/app-outbound-proof-inner.sh" "$ctr:/proof/inner.sh"
docker exec -e UPSTREAM="${UPSTREAM:-1.1.1.1}" "$ctr" bash /proof/inner.sh
rc=$?
docker rm -f -v "$ctr" >/dev/null 2>&1; trap - EXIT
echo; echo "=== Left behind on this machine"
echo "  containers and networks before/after: $before / $(snap) ($([ "$before" = "$(snap)" ] && echo none left || echo CHANGED))"
echo "  firewall rules before/after: $fw_before / $(fw)"
exit $rc
