#!/usr/bin/env bash
# Destructive checks on the throwaway install-check server (#1817): the things that would break the shared test server.
# Run by release-install-check.sh after the fresh install, on the one server of the run, before the server is deleted.
#   #1769  Docker restarts: the Runner reconnects and an app deploy works afterwards
#   #1752  the main disk fills past 80%: Studio's Home shows the disk warning
#   #1762  the installer's SSH and firewall check sees an extra open port and changes nothing; key login still works
#   #1761  password-reset limit answers 429; junk 404s and bad API keys sent from the server itself get a fail2ban
#          ban of that server-side address on the app ports only, then unbanned (the runner is allowlisted, #2092)
# Environment: DOMAIN, EMAIL, PASSWORD (never printed), SERVER_IP, SSH_KEY (file), and GITHUB_STEP_SUMMARY (optional).
# Each check prints PASS or FAIL with its issue and appends the line to the run summary; any FAIL fails the run after
# every check ran and the server is put back (disk file removed, listener stopped, address unbanned).
set -uo pipefail

DOMAIN="${DOMAIN:?DOMAIN is required}"
EMAIL="${EMAIL:?EMAIL is required}"
PASSWORD="${PASSWORD:?PASSWORD is required}"
SERVER_IP="${SERVER_IP:?SERVER_IP is required}"
SSH_KEY="${SSH_KEY:?SSH_KEY is required}"
API="https://api.$DOMAIN"
ssh_opts=(-i "$SSH_KEY" -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR -o ConnectTimeout=15 -o ServerAliveInterval=30 -o ServerAliveCountMax=10)
remote() { ssh "${ssh_opts[@]}" "root@$SERVER_IP" "$@"; }
summary() { if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then printf '%s\n' "$*" >> "$GITHUB_STEP_SUMMARY"; fi; }
failures=0
result() { # result PASS|FAIL ISSUE TEXT
    printf '%s #%s %s\n' "$1" "$2" "$3"
    summary "- destructive check $1 #$2: $3"
    [[ "$1" == PASS ]] || failures=$((failures + 1))
}
http() { curl -s -o /dev/null -m 20 -w '%{http_code}' "$@" || true; }

fill_file=/var/ci-disk-fill
listener_pid_file=/root/ci-port-listener.pid
banned_ip=''
cleanup() {
    remote "rm -f $fill_file; [ -f $listener_pid_file ] && kill \$(cat $listener_pid_file) 2>/dev/null; rm -f $listener_pid_file" >/dev/null 2>&1 || true
    if [[ -n "$banned_ip" ]]; then
        remote "for j in automaton-signin automaton-scanner; do fail2ban-client set \$j unbanip $banned_ip; done" >/dev/null 2>&1 || true
    fi
}
trap cleanup EXIT

# Fill the main disk to about 85% so the warning level (80%) is passed; the Runner reports on start and every 5 minutes.
remote "set -e; used=\$(df --output=pcent / | tail -1 | tr -dc 0-9); total=\$(df -B1 --output=size / | tail -1 | tr -dc 0-9)
if [ \"\$used\" -lt 85 ]; then fallocate -l \$(( total * (85 - used) / 100 )) $fill_file; fi; df --output=pcent / | tail -1" >/dev/null \
    || result FAIL 1752 'could not fill the main disk'

# #1769: restart Docker (also makes the Runner send a fresh host report) and wait for the Runner and a deploy.
live=$(remote "docker info --format '{{.LiveRestoreEnabled}}'" 2>/dev/null || echo unknown)
echo "Docker live-restore: $live"
remote 'systemctl restart docker' || result FAIL 1769 'systemctl restart docker failed'
if remote 'bash -s' <<'REMOTE'
set -u
export PATH="$HOME/.local/bin:$PATH"
for i in $(seq 1 18); do
    if automaton runners 2>/dev/null | grep -w main | grep -qw connected; then break; fi
    sleep 5
done
cd /root/hello || exit 1
for i in $(seq 1 12); do
    automaton deploy --non-interactive >/dev/null 2>&1 && exit 0
    sleep 10
done
exit 1
REMOTE
then result PASS 1769 'after systemctl restart docker the Runner reconnected and an app deploy worked'
else result FAIL 1769 'after systemctl restart docker the Runner did not reconnect or a deploy failed within the wait'; fi

# #1752: the disk warning card appears on Studio's Home (disk-low:/) once the Runner reports.
token=$(jq -n --arg e "$EMAIL" --arg p "$PASSWORD" '{email:$e,password:$p}' |
    curl -s -m 20 -X POST "$API/api/Account/LoginUser" -H 'Content-Type: application/json' --data-binary @- | jq -r '.accessToken // empty')
seen=no
if [[ -n "$token" ]]; then
    for _ in $(seq 1 40); do
        if curl -s -m 20 "$API/api/home" -H "Authorization: Bearer $token" | jq -e '[.needsYou[]? | select(.kind == "disk-low")] | length > 0' >/dev/null 2>&1; then seen=yes; break; fi
        sleep 10
    done
fi
remote "rm -f $fill_file"
if [[ "$seen" == yes ]]; then result PASS 1752 'with the main disk above 80% full the disk warning appeared on Home'
else result FAIL 1752 'the disk warning did not appear on Home within about 7 minutes of filling the main disk'; fi

# #1762: an extra port open to the internet is found by the installer's check, nothing is changed, key login still works.
remote "nohup python3 -m http.server 5432 --bind 0.0.0.0 >/dev/null 2>&1 & echo \$! > $listener_pid_file; sleep 2"
with_port=$(remote 'python3 /opt/automaton-server/host_security.py --json' 2>/dev/null | jq -r '[.findings[].id] | join(" ")' 2>/dev/null || echo error)
remote "kill \$(cat $listener_pid_file) 2>/dev/null; rm -f $listener_pid_file"
without_port=$(remote 'python3 /opt/automaton-server/host_security.py --json' 2>/dev/null | jq -r '[.findings[].id] | join(" ")' 2>/dev/null || echo error)
if [[ "$with_port" != error && "$without_port" != error && " $with_port " == *' port-tcp-5432 '* && " $without_port " != *' port-tcp-5432 '* \
    && "$(sed 's/ *port-tcp-5432//' <<< "$with_port")" == "$without_port" ]] && remote true; then
    result PASS 1762 'the SSH and firewall check reported the extra open port 5432 (and only that one more finding), changed nothing, and key login still works'
else
    result FAIL 1762 "the SSH and firewall check gave unexpected findings (with port: $with_port; without: $without_port)"
fi

# #1761: the password-reset limit, then proof that both web jails ban an address that is not the runner's.
# The throwaway server allowlists the runner before the scans (#2092), so the attack traffic comes from the server
# itself and the ban, the block and the unban are all observed from there. The Docker restart and the full disk above
# leave the jails with no monitored log file (run 46544667970: "No file is currently monitored"), and Docker's restart
# rebuilds the DOCKER-USER chain; restart fail2ban so it re-reads the log and re-hooks its chain.
remote 'systemctl restart fail2ban' >/dev/null 2>&1 || true
sleep 5
reset_429=no
for _ in $(seq 1 12); do
    [[ "$(http -X POST "$API/api/Account/ResetUserPassword" -H 'Content-Type: application/json' --data-binary '{"email":"nobody@example.invalid","password":"Aa1!x-not-real","code":"x"}')" == 429 ]] && { reset_429=yes; break; }
done
# The runner's exemption survives the restart above: jail.local carries it, not the running config.
my_ip=$(remote 'echo ${SSH_CONNECTION%% *}' 2>/dev/null || true)   # this runner's address as the server sees it
runner_ignored=no
if [[ -n "$my_ip" ]]; then
    ignore_list=$(remote 'fail2ban-client get automaton-scanner ignoreip' 2>/dev/null || true)
    grep -qwF "$my_ip" <<< "$ignore_list" && runner_ignored=yes
fi
# The ban target is a container with its own address on its own bridge. A container on Docker's default bridge reaches the
# server's public name through the bridge gateway (172.18.0.1): Traefik logs that address, but the packets leave the host
# itself, never cross the FORWARD chain where fail2ban's DOCKER-USER rule sits, so a recorded ban did not block (run
# 47122888217). From a second bridge the traffic is forwarded like a real client's, with a stable source address.
remote 'docker network inspect ci-ban-net >/dev/null 2>&1 || docker network create --subnet 172.29.77.0/24 ci-ban-net >/dev/null' >/dev/null 2>&1 || true
server_client_ip() { # the address Traefik logs for a request made on the server itself: the ban target below
    local probe="ci-ban-probe-$RANDOM-$RANDOM"
    remote "curl() { docker run --rm --network ci-ban-net --ip 172.29.77.10 curlimages/curl \"\$@\"; }; curl -s -o /dev/null -m 10 'https://api.$DOMAIN/api/$probe'" >/dev/null 2>&1 || true
    remote "bash -s" "$probe" <<'REMOTE' 2>/dev/null
probe="$1"
log=$(grep -ho '/[^ ]*access.log' /etc/fail2ban/jail.d/automaton.conf | head -n1)
grep -F "/$probe" "$log" 2>/dev/null | tail -n 1 | grep -o '"ClientHost":"[^"]*' | cut -d'"' -f4
REMOTE
}
# Probes run from a container: traffic from the host itself never crosses the FORWARD chain, where fail2ban bans (DOCKER-USER).
server_health() { remote "docker pull -q curlimages/curl >/dev/null 2>&1; curl() { docker run --rm --network ci-ban-net --ip 172.29.77.10 curlimages/curl \"\$@\"; }; curl -s -o /dev/null -m 20 -w '%{http_code}' 'https://api.$DOMAIN/health'" 2>/dev/null || true; }
jail_bans() { # $1 jail $2 ip
    remote "fail2ban-client status $1" 2>/dev/null | grep -E 'Banned IP list:' | grep -qwF "$2"
}
wait_ban() { # $1 jail $2 ip: up to a minute for failures to travel from Traefik's log into a ban
    local _
    for _ in $(seq 1 12); do
        jail_bans "$1" "$2" && return 0
        sleep 5
    done
    return 1
}
test_ip=$(server_client_ip || true)
test_ip_usable=no
if [[ -n "$test_ip" && "$test_ip" =~ ^[0-9a-fA-F.:]+$ && "$test_ip" != "$my_ip" ]]; then
    ignore_list=$(remote 'fail2ban-client get automaton-signin ignoreip' 2>/dev/null || true)
    grep -qwF "$test_ip" <<< "$ignore_list" || test_ip_usable=yes
fi
scanner_ban=no; scanner_blocked=no; scanner_unbanned=no
signin_ban=no; signin_blocked=no; signin_unbanned=no
key_429=no
if [[ "$test_ip_usable" == yes ]]; then
    banned_ip="$test_ip"
    # Scanner jail: 60 junk-path 404s from the server (the jail needs 30 in 60 seconds).
    remote "bash -s" "$DOMAIN" <<'REMOTE' >/dev/null 2>&1 || true
curl() { docker run --rm --network ci-ban-net --ip 172.29.77.10 curlimages/curl "$@"; }
for i in $(seq 1 60); do
    curl -s -o /dev/null -m 10 "https://api.$1/.env?ci-scan-proof=$i" || true
done
REMOTE
    if wait_ban automaton-scanner "$test_ip"; then
        scanner_ban=yes
        [[ "$(server_health)" == 000 ]] && scanner_blocked=yes
        remote "fail2ban-client set automaton-scanner unbanip $test_ip" >/dev/null 2>&1 || true
        [[ "$(server_health)" == 200 ]] && scanner_unbanned=yes
    fi
    # Sign-in jail: bad API keys from the server until 429, then more rejected keys (the jail needs 20 failure
    # lines in its window; the 429 lines count too).
    key_429_out=$(remote "bash -s" "$DOMAIN" <<'REMOTE' 2>/dev/null || true
curl() { docker run --rm --network ci-ban-net --ip 172.29.77.10 curlimages/curl "$@"; }
for i in $(seq 1 60); do
    code=$(curl -s -o /dev/null -m 10 -w '%{http_code}' -H 'X-API-Key: ci-bad-key' "https://api.$1/api/home" || true)
    if [ "$code" = 429 ]; then echo yes; break; fi
done
REMOTE
)
    [[ "$key_429_out" == yes ]] && key_429=yes
    remote "bash -s" "$DOMAIN" <<'REMOTE' >/dev/null 2>&1 || true
curl() { docker run --rm --network ci-ban-net --ip 172.29.77.10 curlimages/curl "$@"; }
for i in $(seq 1 25); do
    curl -s -o /dev/null -m 10 -H 'X-API-Key: ci-bad-key' "https://api.$1/api/home" || true
done
REMOTE
    if wait_ban automaton-signin "$test_ip"; then
        signin_ban=yes
        [[ "$(server_health)" == 000 ]] && signin_blocked=yes
        remote "fail2ban-client set automaton-signin unbanip $test_ip" >/dev/null 2>&1 || true
        [[ "$(server_health)" == 200 ]] && signin_unbanned=yes
    fi
fi
if [[ "$reset_429" == yes && "$runner_ignored" == yes && "$test_ip_usable" == yes && "$key_429" == yes \
    && "$scanner_ban" == yes && "$scanner_blocked" == yes && "$scanner_unbanned" == yes \
    && "$signin_ban" == yes && "$signin_blocked" == yes && "$signin_unbanned" == yes ]]; then
    result PASS 1761 "the password-reset limit answered 429, the runner stayed allowlisted, and both jails banned server-side attack traffic ($test_ip) on the app ports and unbanned it"
else
    result FAIL 1761 "rate limit, allowlist or ban proof missing (reset 429: $reset_429, runner allowlisted: $runner_ignored, ban target: ${test_ip:-none} usable: $test_ip_usable, API key 429: $key_429, scanner banned: $scanner_ban blocked: $scanner_blocked unbanned: $scanner_unbanned, signin banned: $signin_ban blocked: $signin_blocked unbanned: $signin_unbanned)"
    # Help the next run: are the jails up, did they see failures, did Traefik log the failure header?
    remote 'grep -n logpath /etc/fail2ban/jail.d/automaton.conf; ls -l $(grep -ho "/[^ ]*access.log" /etc/fail2ban/jail.d/automaton.conf | head -n1); fail2ban-client status automaton-scanner; fail2ban-client status automaton-signin; journalctl -u fail2ban --no-pager -n 15 | cut -c1-200' 2>&1 | sed 's/^/  diag: /' || true
    remote 'v=$(docker volume inspect -f "{{.Mountpoint}}" $(docker volume ls -q | grep -i cert | head -1)); f=$v/logs/access.log; systemctl is-active fail2ban; fail2ban-client get automaton-signin logpath; fail2ban-client get automaton-signin maxretry; echo "access.log lines: $(wc -l < $f), auth-failure lines: $(grep -c X-Automaton-Auth-Failure $f)"; grep X-Automaton-Auth-Failure $f | tail -n 1 | cut -c1-400; fail2ban-regex $f /etc/fail2ban/filter.d/automaton-signin.conf 2>&1 | grep -E "Lines:|Failregex"' 2>&1 | sed 's/^/  diag: /' || true
fi
cleanup
banned_ip=''

(( failures == 0 )) || { echo "::error::$failures destructive check(s) failed (see the lines above)" >&2; exit 1; }
echo 'All destructive checks passed'
