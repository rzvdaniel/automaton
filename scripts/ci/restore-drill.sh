#!/usr/bin/env bash
# Checks production's real off-site backup (automaton#1915).
#   restore-drill.sh archive   newest .tar.age is under 26 h old and within 20% of the previous one's size; it decrypts and its
#                              SHA256SUMS verify. No server.
#   restore-drill.sh drill     installs the current release on a throwaway Hetzner server, restores the newest archive with the
#                              real key and checks the result; the server and its DNS records are deleted on exit.
# Environment: BACKUP_KEY (the age identity line), R2_ACCESS_KEY_ID, R2_SECRET_ACCESS_KEY, R2_ENDPOINT, optional R2_BUCKET
# (automaton-backups) and R2_PREFIX (automaton/api.automaton.monster/), VERSION (drill: default newest server release),
# HCLOUD_TOKEN, CLOUDFLARE_DNS_TOKEN, CI_TLS_CERT / CI_TLS_KEY, RUN_ID, SERVER_TYPES, LOCATIONS, RESULT_FILE (one line per check).
# Secrets are never printed. The key lives in a umask-077 temp file that is removed on exit.
set -euo pipefail
umask 077

mode="${1:-}"
[[ "$mode" == archive || "$mode" == drill ]] || { echo "Usage: restore-drill.sh archive|drill" >&2; exit 2; }
fail() { printf '::error::%s\n' "$*" >&2; exit 1; }
: "${BACKUP_KEY:?}" "${R2_ACCESS_KEY_ID:?}" "${R2_SECRET_ACCESS_KEY:?}" "${R2_ENDPOINT:?}"
bucket="${R2_BUCKET:-automaton-backups}"
prefix="${R2_PREFIX:-automaton/api.automaton.monster/}"
result="${RESULT_FILE:-/dev/null}"
: > "$result"
ok() { printf '%s\n' "- ✅ $*" | tee -a "$result"; }

work=$(mktemp -d)
server_id=''; ssh_key_id=''; firewall_id=''; zone_id=''; ip=''; domain=''
cleanup() {
    set +e
    if [[ "$mode" == drill ]]; then
        [[ -n "$server_id" ]] && hcloud server delete "$server_id" >/dev/null && echo "Deleted server $server_id"
        [[ -n "$ssh_key_id" ]] && hcloud ssh-key delete "$ssh_key_id" >/dev/null
        if [[ -n "$firewall_id" ]]; then for _ in 1 2 3 4 5 6; do hcloud firewall delete "$firewall_id" >/dev/null 2>&1 && break; sleep 5; done; fi
        dns_delete
    fi
    rm -rf -- "$work"
}
trap cleanup EXIT
dns_delete() { :; }

# The key goes to a file, never into a command line or the log.
printf '%s\n' "$BACKUP_KEY" | grep -v '^#' > "$work/backup-key"
grep -q '^AGE-SECRET-KEY-' "$work/backup-key" || fail 'BACKUP_KEY is not an age secret key line'

export AWS_ACCESS_KEY_ID="$R2_ACCESS_KEY_ID" AWS_SECRET_ACCESS_KEY="$R2_SECRET_ACCESS_KEY" AWS_DEFAULT_REGION=auto AWS_EC2_METADATA_DISABLED=true
s3() { aws --endpoint-url "$R2_ENDPOINT" "$@"; }

# --- the archive check (both modes download the newest archive) ---
listing=$(s3 s3api list-objects-v2 --bucket "$bucket" --prefix "$prefix" --output json) || fail 'Could not list the R2 bucket (token or endpoint wrong)'
mapfile -t objs < <(jq -r '[.Contents // [] | .[] | select(.Key | endswith(".tar.age"))] | sort_by(.LastModified) | reverse | .[] | "\(.Key)\t\(.Size)\t\(.LastModified)"' <<< "$listing")
(( ${#objs[@]} >= 1 )) || fail "No .tar.age archive under $bucket/$prefix"
IFS=$'\t' read -r key size modified <<< "${objs[0]}"
age_h=$(( ( $(date -u +%s) - $(date -u -d "$modified" +%s) ) / 3600 ))
(( age_h < 26 )) || fail "The newest archive is $age_h h old (limit 26 h): $(basename "$key")"
ok "newest archive $(basename "$key") is ${age_h} h old (limit 26 h)"
if (( ${#objs[@]} >= 2 )); then
    IFS=$'\t' read -r _ prev_size _ <<< "${objs[1]}"
    diff=$(( size > prev_size ? size - prev_size : prev_size - size ))
    (( prev_size > 0 && diff * 100 <= prev_size * 20 )) || fail "Archive size $size differs more than 20% from the previous one ($prev_size)"
    ok "size $size is within 20% of the previous archive ($prev_size)"
else
    ok "size $size (no previous archive to compare)"
fi

s3 s3 cp "s3://$bucket/$key" "$work/backup.tar.age" --only-show-errors || fail 'Could not download the newest archive'
command -v age >/dev/null || { sudo apt-get update -qq && sudo apt-get install -y -qq age; } >/dev/null
if [[ "$mode" == archive ]]; then
    age --decrypt -i "$work/backup-key" -o "$work/backup.tar" "$work/backup.tar.age" || fail 'The archive does not decrypt with BACKUP_KEY'
    ok 'archive decrypts with the real key'
    # Reject unsafe members before extracting.
    tar -tf "$work/backup.tar" | grep -qE '(^/|\.\./)' && fail 'Archive contains an unsafe path'
    mkdir "$work/x"; tar -xf "$work/backup.tar" -C "$work/x" --no-same-owner
    dir=$(find "$work/x" -mindepth 1 -maxdepth 1 -type d -name 'automaton-*' | head -1)
    [[ -n "$dir" && -f "$dir/SHA256SUMS" && -f "$dir/database.dump" ]] || fail 'The archive has no backup directory with SHA256SUMS and database.dump'
    (cd "$dir" && sha256sum -c --quiet SHA256SUMS) || fail 'SHA256SUMS does not verify'
    ok "SHA256SUMS verifies ($(wc -l < "$dir/SHA256SUMS") files)"
    exit 0
fi

# --- the full drill ---
: "${HCLOUD_TOKEN:?}" "${CLOUDFLARE_DNS_TOKEN:?}" "${CI_TLS_CERT:?}" "${CI_TLS_KEY:?}"
zone_name="${CI_DOMAIN:-automatontest.fyi}"
domain="ci.$zone_name"
email="${CI_EMAIL:-admin@$zone_name}"
run_id="${RUN_ID:-local-$$}"
label='automaton-ci=true'
names=(api studio store apps '*.apps')
cf() { curl -fsS -X "$1" "https://api.cloudflare.com/client/v4/$2" -H "Authorization: Bearer $CLOUDFLARE_DNS_TOKEN" -H 'Content-Type: application/json' ${3:+--data "$3"}; }
dns_delete() {
    [[ -n "$zone_id" ]] || return 0
    local n id
    for n in "${names[@]}"; do
        for id in $(cf GET "zones/$zone_id/dns_records?type=A&name=$n.$domain" | jq -r '.result[].id'); do cf DELETE "zones/$zone_id/dns_records/$id" >/dev/null || true; done
    done
}
ssh_opts=(-i "$work/ssh" -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR -o ConnectTimeout=15 -o ServerAliveInterval=30 -o ServerAliveCountMax=10)
# Same compose command restore.sh uses (a bare `docker compose` lacks release.env and fails on missing image variables).
dc='docker compose --project-directory /opt/automaton-server --env-file /opt/automaton-server/release.env --env-file /opt/automaton-server/.env -f /opt/automaton-server/compose.yaml'
remote() { ssh "${ssh_opts[@]}" "root@$ip" "$@"; }

version="${VERSION:-}"
[[ -n "$version" ]] || version=$(gh release list --limit 100 --json tagName,isDraft,isPrerelease --jq '[.[] | select((.isDraft or .isPrerelease) | not) | select(.tagName | startswith("server-v"))][0].tagName' | sed 's/^server-v//')
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][a-zA-Z0-9.-]+)?$ ]] || fail "Bad version '$version'"
tag="server-v$version"

ssh-keygen -q -t ed25519 -N '' -f "$work/ssh"
ssh_key_id=$(hcloud ssh-key create --name "automaton-ci-$run_id-drill" --public-key-from-file "$work/ssh.pub" --label "$label" -o json | jq -r '.ssh_key.id')
cat > "$work/user-data" <<YAML
#cloud-config
disable_root: false
ssh_authorized_keys:
  - $(cat "$work/ssh.pub")
write_files:
  - path: /root/ci-cert.pem
    permissions: "0644"
    encoding: b64
    content: $(printf '%s' "$CI_TLS_CERT" | base64 -w0)
  - path: /root/ci-key.pem
    permissions: "0600"
    encoding: b64
    content: $(printf '%s' "$CI_TLS_KEY" | base64 -w0)
runcmd:
  - curl -fL https://github.com/rzvdaniel/automaton/releases/download/$tag/install-automaton.sh -o /root/install-automaton.sh
  - bash /root/install-automaton.sh --version $tag --unattended --domain $domain --email $email --admin-email $email --tls-mode custom --cert-file /root/ci-cert.pem --key-file /root/ci-key.pem
YAML
# Firewall first: the server is created behind it, so the restored production copy is reachable only from this runner.
runner_ip=$(curl -fsS --retry 3 https://api.ipify.org) && [[ "$runner_ip" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail 'Could not find the runner IP'
cat > "$work/fw.json" <<JSON
[{"direction":"in","protocol":"tcp","port":"22","source_ips":["$runner_ip/32"]},
 {"direction":"in","protocol":"tcp","port":"80","source_ips":["$runner_ip/32"]},
 {"direction":"in","protocol":"tcp","port":"443","source_ips":["$runner_ip/32"]}]
JSON
firewall_id=$(hcloud firewall create --name "automaton-ci-$run_id-drill" --rules-file "$work/fw.json" --label "$label" --label "run=$run_id" -o json | jq -r '.firewall.id')
[[ -n "$firewall_id" && "$firewall_id" != null ]] || fail 'Could not create the firewall'
for t in ${SERVER_TYPES:-cx23 cpx12}; do
    for l in ${LOCATIONS:-nbg1 fsn1 hel1}; do
        if out=$(hcloud server create --name "automaton-ci-$run_id-drill" --type "$t" --location "$l" --image ubuntu-24.04 --ssh-key "$ssh_key_id" --firewall "$firewall_id" \
                --user-data-from-file "$work/user-data" --label "$label" --label "run=$run_id" -o json 2>"$work/err"); then
            server_id=$(jq -r '.server.id' <<< "$out"); ip=$(jq -r '.server.public_net.ipv4.ip' <<< "$out"); break 2
        fi
        echo "Could not create $t in $l: $(head -c 300 "$work/err")"
    done
done
[[ -n "$server_id" ]] || fail 'No server could be created'
zone_id=$(cf GET "zones?name=$zone_name" | jq -r '.result[0].id // empty'); [[ -n "$zone_id" ]] || fail "Zone $zone_name not found"
dns_delete
for n in "${names[@]}"; do cf POST "zones/$zone_id/dns_records" "$(jq -n --arg n "$n.$domain" --arg ip "$ip" '{type:"A",name:$n,content:$ip,ttl:60,proxied:false}')" >/dev/null; done
ok "server created, release $version installing"

wait_healthy() {
    local deadline=$(( $(date +%s) + 2700 ))
    until [[ "$(curl -s -o /dev/null -w '%{http_code}' "https://api.$domain/health" || true)" == 200 ]]; do
        (( $(date +%s) < deadline )) || fail 'The server did not become healthy within 45 minutes'
        sleep 5
    done
}
wait_healthy
deadline=$(( $(date +%s) + 900 ))
until remote 'flock -n /run/lock/automaton-install.lock true' 2>/dev/null; do
    (( $(date +%s) < deadline )) || fail 'First-boot install did not finish within 15 minutes'
    sleep 5
done
ok "fresh install of $version is healthy"

# A password the drill knows, set on the fresh install's administrator before the restore; its hash is put on one restored
# account afterwards, so the sign-in check proves the restored account row and the server's hash verification work.
psql_remote() { remote "$dc exec -T postgres psql -U automaton -d automaton -At"; }
link=$(remote "sed -n 's#^\(https://[^ ]*\)\$#\1#p' /root/automaton-admin-link.txt 2>/dev/null | head -1" || true)
code_param=$(python3 -I -c 'import sys,urllib.parse as u; print(u.parse_qs(u.urlparse(sys.argv[1]).query).get("code",[""])[0])' "$link")
[[ -n "$code_param" ]] || fail 'The fresh install wrote no administrator password link'
drill_password="Aa1!$(openssl rand -base64 24 | tr -d '\n=')"
status=$(jq -n --arg e "$email" --arg p "$drill_password" --arg c "$code_param" '{email:$e,password:$p,code:$c}' |
    curl -s -o /dev/null -w '%{http_code}' -X POST "https://api.$domain/api/Account/ResetUserPassword" -H 'Content-Type: application/json' --data-binary @-)
[[ "$status" == 204 || "$status" == 200 ]] || fail "Setting the drill administrator password returned HTTP $status"
drill_hash=$(psql_remote <<< "select \"PasswordHash\" from \"AspNetUsers\" where \"NormalizedEmail\" = upper('$email');" | tr -d '[:space:]')
[[ "$drill_hash" =~ ^[A-Za-z0-9+/=]{20,}$ ]] || fail 'Could not read the drill administrator password hash'

scp "${ssh_opts[@]}" "$work/backup.tar.age" "root@$ip:/root/backup.tar.age" >/dev/null
remote 'install -m 0600 /dev/stdin /root/backup-key' < "$work/backup-key"
# What the archive holds, to compare with the restored server (names and counts only, no contents).
compare_tool="$(dirname "${BASH_SOURCE[0]}")/restore-compare.sh"
mkdir "$work/held"
age --decrypt -i "$work/backup-key" "$work/backup.tar.age" 2>/dev/null | tar -xf - -C "$work/held" --no-same-owner || fail 'The archive could not be unpacked for the comparison'
held=$(find "$work/held" -mindepth 1 -maxdepth 1 -type d -name 'automaton-*' | head -1)
[[ -n "$held" && -f "$held/database.dump" ]] || fail 'The archive has no backup directory with database.dump'
cp "$held/app-data/manifest.tsv" "$work/manifest.tsv" 2>/dev/null || : > "$work/manifest.tsv"
# The worker must never start with production's data: a compose override hides it from restore.sh (it only restarts the
# services compose lists), and the fresh-install worker is stopped before the restore.
remote "$dc stop worker && printf 'services:\\n  worker:\\n    profiles: [never]\\n' > /opt/automaton-server/compose.override.yaml" >/dev/null 2>&1 || fail 'Could not keep the worker from starting'
if ! remote "bash /opt/automaton-server/restore.sh --archive /root/backup.tar.age --key /root/backup-key --confirm $domain" > "$work/restore.log" 2>&1; then
    echo '--- restore output (secrets filtered)'; tail -n 25 "$work/restore.log" | grep -viE 'token|secret|password|AGE-SECRET' || true
    fail 'restore.sh failed with the real archive and key'
fi
remote 'rm -f /root/backup-key /root/backup.tar.age'
# Prove both: only the runner can reach the server, and the worker never ran after the restore.
[[ "$(remote "docker inspect --format '{{.State.Running}} {{.State.StartedAt}}' \$($dc ps -aq worker)" | awk '{print $1}')" == false ]] || fail 'The restored worker is running'
started=$(remote "docker inspect --format '{{.State.StartedAt}}' \$($dc ps -aq worker)")
fw_rules=$(hcloud firewall describe "$firewall_id" -o json | jq -c '[.rules[] | .source_ips[]] | unique')
[[ "$fw_rules" == "[\"$runner_ip/32\"]" ]] || fail 'The firewall allows more than the runner'
ok "firewall allows only the runner ($runner_ip/32); worker is not running (it last started at $started)"
wait_healthy
ok 'restore.sh --archive --key --confirm finished with the real archive'

[[ "$(curl -s -o /dev/null -w '%{http_code}' "https://studio.$domain/" || true)" == 200 ]] || fail 'Restored server: Studio is not 200'
ok 'Studio answers 200'

# Every app's files and every table's rows against what the archive holds (restore-compare.sh).
bash "$compare_tool" app-expected "$held" > "$work/expected"
remote "$dc exec -T postgres pg_restore --data-only -f -" < "$held/database.dump" | bash "$compare_tool" tables-expected >> "$work/expected" || fail 'Could not read the table row counts from the dump'
grep -q '^app' "$work/expected" || fail 'The archive manifest lists no app data (needs Release A on production, #1834)'
scp "${ssh_opts[@]}" "$compare_tool" "$work/manifest.tsv" "root@$ip:/root/" >/dev/null
remote 'bash /root/restore-compare.sh app-actual /root/manifest.tsv' > "$work/actual" || fail 'Could not measure the restored app data'
remote "$dc exec -T postgres psql -U automaton -d automaton -At -f -" < <(bash "$compare_tool" counts-sql) | bash "$compare_tool" tables-actual >> "$work/actual" || fail 'Could not count the restored rows'
if compared=$(bash "$compare_tool" compare "$work/expected" "$work/actual"); then ok "$compared"; else echo "$compared"; fail 'The restored server does not match the archive (see the lines above)'; fi

# API key from the backup: check a stored key row exists in the restored database (not that the API accepts one).
keys=$(remote "$dc exec -T postgres psql -U automaton -d automaton -Atc 'select count(*) from \"ApiKeys\"'" 2>/dev/null | tr -d '[:space:]')
[[ "$keys" =~ ^[0-9]+$ && "$keys" -gt 0 ]] || fail 'The restored database has no API keys'
ok "restored database holds $keys API keys"

# The restored server must be usable: sign in as a restored account, and enroll a Runner on it.
usable_tool="$(dirname "${BASH_SOURCE[0]}")/restore-usable.sh"
scp "${ssh_opts[@]}" "$usable_tool" "root@$ip:/root/" >/dev/null
restored_email=$(psql_remote <<< 'select u."Email" from "AspNetUsers" u order by exists(select 1 from "AspNetUserRoles" r where r."UserId" = u."Id") desc, u."Email" limit 1;' | tr -d '[:space:]')
[[ "$restored_email" =~ ^[^@\'\"]+@[^@\'\"]+$ ]] || fail 'The restored database has no usable user account'
secrets_said=$(remote 'bash /root/restore-usable.sh two-factor-secrets') || { printf '%s\n' "$secrets_said"; fail 'Restored server: enrolled two-factor secrets cannot be read'; }
ok "$secrets_said"
bash "$usable_tool" prepare-sql "$restored_email" "$drill_hash" | psql_remote >/dev/null || fail 'Could not prepare the restored account for the sign-in check'
printf '%s' "$drill_password" | remote 'install -m 0600 /dev/stdin /root/drill-password'
remote "export PATH=\"\$HOME/.local/bin:\$PATH\"; command -v automaton >/dev/null || curl -fsSL https://github.com/rzvdaniel/automaton/releases/download/$tag/install.sh | AUTOMATON_VERSION=$tag sh" >/dev/null 2>&1 || fail 'Could not install the CLI on the restored server'
remote "bash /root/restore-usable.sh sign-in https://api.$domain '$restored_email' /root/drill-password" || fail 'Restored server: sign-in with a restored account failed'
remote 'rm -f /root/drill-password'
ok 'signed in with an account from the restored database (its password hash replaced by a known one, its second factor removed)'
remote 'bash /root/restore-usable.sh runner drill-restored' || fail 'Restored server: a Runner did not connect'
ok 'a Runner enrolled on the restored server and connected'
