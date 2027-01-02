#!/usr/bin/env bash
# The server side of the weekly new-user test (.github/workflows/new-user-check.yml, docs/maintainers/release-install-check.md).
#   new-user-check.sh create <user>   an empty Hetzner server with its DNS names; <user> may sign in with "ssh server"
#   new-user-check.sh check <folder>  the install in that folder's report.md answers from outside
#   new-user-check.sh clean <folder>  replaces lines that hold a secret in that folder's *.md files
#   new-user-check.sh delete          the server, SSH key and DNS records of this run
# Environment: RUN_ID; create also STATE (the file it writes the domain to); clean CLAUDE_CODE_OAUTH_TOKEN; create and delete HCLOUD_TOKEN and CLOUDFLARE_DNS_TOKEN.
set -euo pipefail

fail() { printf '::error::%s\n' "$*" >&2; exit 1; }
: "${RUN_ID:?}"
zone_name=${CI_DOMAIN:-automatontest.fyi}
name="automaton-ci-$RUN_ID-newuser"
domain="nu$RUN_ID.$zone_name"
cf() { curl -fsS -X "$1" "https://api.cloudflare.com/client/v4/$2" -H @<(printf 'Authorization: Bearer %s' "$CLOUDFLARE_DNS_TOKEN") -H 'Content-Type: application/json' ${3:+--data "$3"}; }
zone() { cf GET "zones?name=$zone_name" | jq -er '.result[0].id'; }

create() {
    local user=$1 home ip='' out type location host zone_id n
    home=$(getent passwd "$user" | cut -d: -f6)
    sudo install -d -m 700 -o "$user" "$home/.ssh"
    sudo -u "$user" ssh-keygen -q -t ed25519 -N '' -f "$home/.ssh/id_ed25519"
    sudo chmod 600 "$home/.ssh/id_ed25519"  # it came out as 0644 on GitHub's runner, and ssh then ignores it
    hcloud ssh-key create --name "$name" --public-key "$(sudo cat "$home/.ssh/id_ed25519.pub")" --label automaton-ci=true >/dev/null
    for type in ${SERVER_TYPES:-cx23 cpx12}; do
        for location in ${LOCATIONS:-nbg1 fsn1 hel1}; do
            out=$(hcloud server create --name "$name" --type "$type" --location "$location" --image "${IMAGE:-ubuntu-24.04}" --ssh-key "$name" \
                --label automaton-ci=true --label "run=$RUN_ID" --label part=newuser -o json) && { ip=$(jq -er '.server.public_net.ipv4.ip' <<< "$out"); break 2; }
        done
    done
    [[ -n "$ip" ]] || fail 'No server type and location could be created'
    echo "$domain" > "$STATE"
    zone_id=$(zone)
    for host in api studio store apps '*.apps'; do
        cf POST "zones/$zone_id/dns_records" "$(jq -n --arg n "$host.$domain" --arg ip "$ip" '{type:"A",name:$n,content:$ip,ttl:60,proxied:false}')" >/dev/null
    done
    printf 'Host server\n  HostName %s\n  User root\n  StrictHostKeyChecking accept-new\n' "$ip" | sudo install -m 600 -o "$user" /dev/stdin "$home/.ssh/config"
    for n in $(seq 1 40); do
        out=$(sudo -H -u "$user" ssh -o BatchMode=yes -o ConnectTimeout=5 server 'cloud-init status --wait >/dev/null; true' 2>&1) && { echo "Server $ip ($type, $location) is ready for $domain"; return; }
        (( n % 10 )) || echo "No sign-in yet: $out"
        sudo rm -f "$home/.ssh/known_hosts"  # in case first boot replaces the host key
        sleep 5
    done
    fail 'The new server never answered over SSH'
}

check() {
    local url code
    [[ -s "$1/report.md" ]] || fail 'The AI wrote no report.md'
    curl -fsS --retry 3 --max-time 20 "https://api.$domain/health" >/dev/null || fail 'Automaton does not answer on the new server'
    url=$(cat "$1"/*.md | grep -oE "https://[a-z0-9-]+\.apps\.${domain//./\\.}" | head -1 || true)
    [[ -n "$url" ]] || fail 'The report names no app address'
    code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 20 "$url" || true)
    [[ "$code" =~ ^(200|30[1-8]|401)$ ]] || fail "The app at $url answers $code"
    echo "Automaton and the app at $url answer ($code)"
}

clean() {
    local f secret='sk-ant|age-secret-key|private key|reset-password|[#&?]code=|(password|token)[`* ]*[:=|]|(password|token) (is|was) [^ ]*[0-9]'
    for f in "$1"/*.md; do
        SECRET="$secret" awk '{ l = tolower($0) } index($0, ENVIRON["CLAUDE_CODE_OAUTH_TOKEN"]) || l ~ ENVIRON["SECRET"] { print "[line removed: it may hold a secret]"; next } 1' "$f" > "$1/clean"
        mv "$1/clean" "$f"
    done
}

delete() {
    local id zone_id ids
    ids=$(hcloud server list -l "automaton-ci=true,run=$RUN_ID,part=newuser" -o json | jq -r '.[].id')
    for id in $ids; do hcloud server delete "$id"; done
    ids=$(hcloud ssh-key list -l automaton-ci=true -o json | jq -r --arg n "$name" '.[] | select(.name == $n) | .id')
    for id in $ids; do hcloud ssh-key delete "$id"; done
    zone_id=$(zone)
    ids=$(cf GET "zones/$zone_id/dns_records?type=A&name.endswith=.$domain&per_page=100" | jq -r --arg d ".$domain" '.result[] | select(.name | endswith($d)) | .id')
    for id in $ids; do cf DELETE "zones/$zone_id/dns_records/$id" >/dev/null; echo "DNS record $id deleted"; done
}

case "${1:-}" in
    create|check|clean) [[ -n "${2:-}" ]] || fail "$1 needs an argument"; "$1" "$2" ;;
    delete) delete ;;
    *) echo 'Usage: new-user-check.sh create <user> | check <folder> | clean <folder> | delete' >&2; exit 2 ;;
esac
