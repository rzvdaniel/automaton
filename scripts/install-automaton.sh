#!/usr/bin/env bash
# Install a versioned Automaton server release. Re-running preserves configuration/data.
set -euo pipefail
umask 077
original_args=("$@")
install_dir=/opt/automaton-server
config_dir=/etc/automaton
domain=''
email=''
version=''
tls_mode=http
configure_only=false
quiet=false
unattended=false
admin_email=''
connect_runner=true
dns_wait_minutes=30
status_only=false
switch_tls=false
tls_mode_given=false
token_file=''
cert_file=''
key_file=''
public_ips=()
bundle_dir="${AUTOMATON_RELEASE_DIR:-$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)}"
[[ -f "$bundle_dir/configure.py" ]] || bundle_dir="$bundle_dir/../docker/install"
while (($#)); do
    case "$1" in
        --domain) domain="${2:?Missing domain}"; shift 2 ;;
        --public-ip) public_ips+=("${2:?Missing public IP}"); shift 2 ;;
        --email) email="${2:?Missing email}"; shift 2 ;;
        --tls-mode) tls_mode="${2:?Missing TLS mode}"; tls_mode_given=true; shift 2 ;;
        --switch-tls) switch_tls=true; shift ;;
        --cert-file) cert_file="${2:?Missing certificate file}"; shift 2 ;;
        --key-file) key_file="${2:?Missing key file}"; shift 2 ;;
        --cloudflare-token-file) token_file="${2:?Missing token file}"; shift 2 ;;
        --version) version="${2:?Missing release tag}"; shift 2 ;;
        --install-dir) install_dir="${2:?Missing installation directory}"; shift 2 ;;
        --config-dir) config_dir="${2:?Missing configuration directory}"; shift 2 ;;
        --install-docker) shift ;; # Accepted for commands written before Docker installation became automatic.
        --configure-only) configure_only=true; shift ;;
        --quiet) quiet=true; shift ;;
        --unattended) unattended=true; quiet=true; shift ;; # First boot from cloud-init: no prompts, a log file, DNS retries.
        --no-runner) connect_runner=false; shift ;; # Unattended: keep the server for the control plane only.
        --admin-email) admin_email="${2:?Missing administrator email}"; shift 2 ;;
        --dns-wait-minutes) dns_wait_minutes="${2:?Missing minutes}"; [[ "$dns_wait_minutes" =~ ^[0-9]+$ ]] || { echo '--dns-wait-minutes needs a number.' >&2; exit 1; }; shift 2 ;;
        --status) status_only=true; shift ;;
        --help) printf '%s\n' 'Usage: sudo bash install-automaton.sh [--version server-vVERSION] [--domain example.com] [--email admin@example.com]' 'Installs Docker Engine and Compose automatically on Ubuntu and Debian if missing (elsewhere, install Docker first). Existing Docker installations are preserved.' 'Without --version, a standalone installer selects the latest stable public server release; an extracted bundle installs its own version.' 'Optional: --install-dir PATH --config-dir PATH --public-ip ADDRESS --configure-only --status --quiet (do not print the setup link; read it from the secrets/setup-token file)' 'Also connects a Runner named main on this server: asks for the administrator email (or use --admin-email) and makes a one-time password link; --no-runner skips it; --unattended never asks' 'Requires x86_64 Linux with systemd, public DNS and ports 80/443/5671. Optional --tls-mode cloudflare (Cloudflare DNS token) or delegated (one NS record, port 53; no token) enables wildcard certificates. --tls-mode custom --cert-file PEM --key-file PEM installs your own certificate (no Let'\''s Encrypt).' 'Switch an installed server: sudo bash /opt/automaton-server/install.sh --switch-tls --tls-mode cloudflare|delegated|http [--cloudflare-token-file PATH] (token via hidden prompt or AUTOMATON_CLOUDFLARE_TOKEN otherwise)'; exit 0 ;;
        *) printf 'Unknown option: %s\n' "$1" >&2; exit 1 ;;
    esac
done
[[ $EUID == 0 ]] || { echo 'Run the installer with sudo.' >&2; exit 1; }
if $unattended; then
    [[ -n "$domain" && -n "$email" && -n "$admin_email" ]] || { echo '--unattended needs --domain, --email and --admin-email.' >&2; exit 1; }
    # Everything the installer prints goes to this root-only file (no passwords, tokens or keys are ever printed).
    install -m 0600 /dev/null /var/log/automaton-install.log
    exec > >(tee -a /var/log/automaton-install.log) 2>&1
fi
for dir in "$install_dir" "$config_dir"; do
    [[ "$dir" =~ ^/[a-zA-Z0-9_./-]+$ && "$dir" != / ]] || { echo 'Use an absolute directory path without shell metacharacters.' >&2; exit 1; }
    [[ ! -L "$dir" ]] || { echo 'Installation/configuration directories must not be symlinks.' >&2; exit 1; }
done
exec 9>/run/lock/automaton-install.lock
flock -w "${AUTOMATON_LOCK_WAIT_SECONDS:-60}" 9 || { echo 'Another installer is running.' >&2; exit 1; }
unset API_IMAGE WORKER_IMAGE STUDIO_IMAGE STORE_IMAGE RESPONDER_IMAGE POSTGRES_IMAGE RABBITMQ_IMAGE TRAEFIK_IMAGE RUNNER_IMAGE
compose=(docker compose --project-directory "$install_dir" --env-file "$install_dir/release.env" --env-file "$install_dir/.env" -f "$install_dir/compose.yaml")
if [[ -e "$install_dir/compose.override.yaml" || -L "$install_dir/compose.override.yaml" ]]; then
    [[ -f "$install_dir/compose.override.yaml" && ! -L "$install_dir/compose.override.yaml" ]] || { echo 'The installation Compose override must be a regular, non-symlink file.' >&2; exit 1; }
    compose+=(-f "$install_dir/compose.override.yaml")
fi
if $status_only; then
    "${compose[@]}" ps
    exit
fi
verify_https() {
echo 'Waiting for HTTPS certificates…'
explain_https_failure() {
    printf 'The HTTPS check failed at %s. The services may be healthy, but HTTPS is not ready.\n' "$1" >&2
    "${compose[@]}" logs --no-color --since "$certificate_attempt_started" --tail 300 traefik 2>/dev/null \
        | python3 "$bundle_dir/explain_certificate_failure.py" "$domain" || true
    exit 1
}
# Older bundles use /healthz and predate the public /health check.
if grep -Fq 'http://127.0.0.1:8080/health]' "$install_dir/compose.yaml"; then
    api_health=$(curl --fail --silent --retry 12 --retry-delay 10 --retry-all-errors "https://api.$domain/health" 2>/dev/null) \
        || explain_https_failure "https://api.$domain/health"
    printf '%s' "$api_health" | python3 -c 'import json,sys; t=sys.stdin.read().strip(); assert t == "ok" or json.loads(t)["status"] == "ok"' 2>/dev/null || { echo "Unexpected response from https://api.$domain/health." >&2; exit 1; }
fi
studio_status=$(curl --fail --silent --retry 12 --retry-delay 10 --retry-all-errors "https://studio.$domain/api/install/status" 2>/dev/null) \
    || explain_https_failure "https://studio.$domain/api/install/status"
python3 -c 'import json,sys; response=json.load(sys.stdin); assert "installationComplete" in response' <<< "$studio_status" 2>/dev/null \
    || { echo 'The Studio installation status response was invalid.' >&2; exit 1; }
curl --fail --silent --retry 6 --retry-delay 10 --retry-all-errors "https://studio.$domain/" >/dev/null \
    || explain_https_failure "https://studio.$domain/"
curl --fail --silent --retry 6 --retry-delay 10 --retry-all-errors "https://store.$domain/" >/dev/null \
    || printf 'Warning: the app store did not answer at https://store.%s/. Check its DNS record; the rest of the installation is complete.\n' "$domain" >&2
python3 - "$domain" <<'PYBROKER'
import socket, ssl, sys
with socket.create_connection(('127.0.0.1', 5671), timeout=10) as raw:
    with ssl.create_default_context().wrap_socket(raw, server_hostname='api.' + sys.argv[1]) as broker:
        broker.sendall(b'AMQP\x00\x00\x09\x01')
        if not broker.recv(8): raise SystemExit('The Runner broker TLS route did not respond.')
PYBROKER
}
# Delegated mode (#891): the DNS responder runs in a Compose profile; DOMAIN, the profile, the port 53 address and the
# control-port secret live in .env. The secret is kept across reruns so Traefik and the responder always agree.
delegated_bind() { python3 "$bundle_dir/check_dns.py" --bind-address ${public_ips[@]+"${public_ips[@]}"} 2>/dev/null || true; }
set_delegated_env() {
    local env_file="$install_dir/.env" bind='' secret=''
    secret=$(sed -n 's/^ACME_RESPONDER_SECRET=//p' "$env_file" | tail -n1)
    local lines; lines=$(grep -Ev '^(DOMAIN|COMPOSE_PROFILES|DNS_BIND|ACME_RESPONDER_SECRET)=' "$env_file" || true)
    { [[ -z "$lines" ]] || printf '%s\n' "$lines"
      if [[ "$tls_mode" == delegated ]]; then
          bind=$(delegated_bind)
          [[ -n "$secret" ]] || secret=$(python3 -c 'import secrets; print(secrets.token_hex(32))')
          printf 'DOMAIN=%s\nCOMPOSE_PROFILES=delegated\nACME_RESPONDER_SECRET=%s\n' "$domain" "$secret"
          [[ -z "$bind" ]] || printf 'DNS_BIND=%s\n' "$bind"
      fi; } > "$env_file.new"
    chmod 0600 "$env_file.new"; mv "$env_file.new" "$env_file"
}
# Port 53 must be bindable (UDP and TCP) on the address the responder will use; skipped when our own responder holds it.
check_port_53() {
    "${compose[@]}" ps --services --status running 2>/dev/null | grep -qx acme-responder && return 0
    python3 "$bundle_dir/check_dns.py" --port-free "$(delegated_bind)" || {
        echo 'UDP or TCP port 53 is already used on this server (often systemd-resolved listening on all addresses). Free it; nothing was changed.' >&2
        exit 1; }
}
# A switch that fails before the restart puts every file it may have touched back and stops the responder.
switch_backup=''
files_touched=(traefik.yml installation.json appsettings.Production.json dynamic secrets/cloudflare-token)
backup_switch() {
    switch_backup=$(mktemp -d); chmod 0700 "$switch_backup"; trap 'rm -rf "$switch_backup"' EXIT
    responder_was_running=false
    ! "${compose[@]}" ps --services --status running 2>/dev/null | grep -qx acme-responder || responder_was_running=true
    (cd "$config_dir" && cp -a --parents "${files_touched[@]}" "$switch_backup/") && cp -a "$install_dir/.env" "$switch_backup/dotenv"
}
rollback_switch() {
    echo 'The switch failed; restoring the previous TLS configuration.' >&2
    [[ -n "$switch_backup" ]] || exit 1
    cp -a "$switch_backup"/. "$config_dir"/ 2>/dev/null; mv "$config_dir/dotenv" "$install_dir/.env" 2>/dev/null
    # Put the responder back the way it was: a server that was already delegated must keep answering for renewals.
    if $responder_was_running; then "${compose[@]}" up -d acme-responder >/dev/null 2>&1 || true
    else "${compose[@]}" --profile delegated stop acme-responder >/dev/null 2>&1 || true; fi
    "${compose[@]}" up -d --force-recreate traefik api >/dev/null 2>&1 || true
    exit 1
}
if $switch_tls; then
    [[ -f "$install_dir/release.env" && -f "$install_dir/.env" ]] || { echo 'No installation was found to switch. Run the installer without --switch-tls first.' >&2; exit 1; }
    [[ -f "$install_dir/configure.py" && -f "$install_dir/explain_certificate_failure.py" && ( "$tls_mode" != delegated || ( -f "$install_dir/acme_responder.py" && -f "$install_dir/check_dns.py" ) ) ]] || { echo "This server's installed tools predate the TLS switch. Update to a release that includes it first: sudo bash $install_dir/update.sh" >&2; exit 1; }
    bundle_dir="$install_dir"
    $tls_mode_given || { echo 'Say which mode to switch to: --switch-tls --tls-mode cloudflare (delegated or http).' >&2; exit 1; }
    [[ -z "$domain$email" ]] || { echo '--switch-tls changes only the TLS mode; the domain and email cannot be changed.' >&2; exit 1; }
    command -v python3 >/dev/null && docker info >/dev/null || { echo 'Docker and python3 are required.' >&2; exit 1; }
    token_args=()
    [[ -z "$token_file" ]] || token_args=(--cloudflare-token-file "$token_file")
    domain=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["domain"])' "$config_dir/installation.json")
    export CONFIG_DIR="$config_dir"
    backup_switch || { echo 'Could not back up the current configuration. Nothing was changed.' >&2; exit 1; }
    if [[ "$tls_mode" == delegated ]]; then
        # The public DNS check follows the NS record to this server's port 53, so the responder must be running first.
        check_port_53
        set_delegated_env
        "${compose[@]}" up -d acme-responder || rollback_switch
        sleep 3
        python3 "$bundle_dir/check_dns.py" --delegation "$domain" || rollback_switch
    fi
    python3 "$install_dir/configure.py" --config-dir "$config_dir" --switch-tls --tls-mode "$tls_mode" ${token_args[@]+"${token_args[@]}"} || rollback_switch
    [[ "$tls_mode" == delegated ]] || "${compose[@]}" --profile delegated stop acme-responder >/dev/null 2>&1 || true
    set_delegated_env
    "${compose[@]}" config --quiet || rollback_switch
    if [[ "$tls_mode" == delegated ]]; then "${compose[@]}" up -d acme-responder || rollback_switch; else "${compose[@]}" --profile delegated rm -f acme-responder >/dev/null 2>&1 || true; fi
    certificate_attempt_started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
    # Always restart and check, so a switch that failed its HTTPS check can be retried with the same command.
    # Traefik reads its certificate resolver at start; the API rewrites published app routes with the new resolver at start.
    "${compose[@]}" up -d --force-recreate traefik api
    verify_https
    if [[ "$tls_mode" == delegated ]]; then
        echo "TLS mode is delegated: published apps use *.apps.$domain. Let's Encrypt asks this server's DNS responder (port 53) for the challenge; the one record is: $(python3 -c 'import sys; sys.path.insert(0, sys.argv[1]); import check_dns; print(check_dns.delegation_record(sys.argv[2]))' "$bundle_dir" "$domain")"
    elif [[ "$tls_mode" == cloudflare ]]; then
        echo "TLS mode is cloudflare: published apps use *.apps.$domain. Traefik requests the wildcard certificate on first use through the Cloudflare DNS challenge."
    else
        echo 'TLS mode is http (HTTP-validated certificates). The Cloudflare token file is empty; port 80 must stay reachable.'
    fi
    exit 0
fi
if [[ -e "$install_dir/compose.override.yaml" || -L "$install_dir/compose.override.yaml" ]]; then
    echo 'This installation has reviewed Compose overrides. Use update.sh for releases; the fresh installer cannot reconfigure it.' >&2
    exit 1
fi
# Check the host before installing bootstrap dependencies or downloading a release.
[[ "$(uname -s)" == Linux && "$(uname -m)" == x86_64 ]] || { echo "Automaton needs an x86_64 Linux server (found $(uname -s) $(uname -m))." >&2; exit 1; }
[[ -d /run/systemd/system ]] || { echo 'Automaton needs a Linux server that runs systemd.' >&2; exit 1; }
ID=''; ID_LIKE=''; VERSION_CODENAME=''; PRETTY_NAME='this Linux distribution'
[[ -r /etc/os-release ]] && source /etc/os-release
# Packages are installed automatically only where apt is available; elsewhere the person installs them first.
install_packages() {
    if command -v apt-get >/dev/null; then
        apt-get update
        DEBIAN_FRONTEND=noninteractive apt-get install -y "$@"
    else
        echo "Install these packages with your package manager, then run the installer again: $*" >&2
        exit 1
    fi
}
# Docker publishes apt repositories for Ubuntu and Debian themselves (not for derivatives with their own codenames).
docker_apt_distribution=''
[[ "$ID" == ubuntu || "$ID" == debian ]] && docker_apt_distribution=$ID
# Download the complete release when this script was downloaded by itself.
if [[ ! -f "$bundle_dir/release.env" ]]; then
    if ! command -v python3 >/dev/null || ! command -v curl >/dev/null; then
        install_packages ca-certificates curl python3
    fi
    if [[ -z "$version" ]]; then
        version=$(python3 - <<'PY'
import json, re, urllib.request
versions = []
for page in range(1, 100):
    url = f'https://api.github.com/repos/rzvdaniel/automaton/releases?per_page=100&page={page}'
    request = urllib.request.Request(url, headers={'User-Agent': 'automaton-server-installer'})
    with urllib.request.urlopen(request, timeout=20) as response:
        releases = json.load(response)
    if not releases:
        break
    versions.extend(release['tag_name'] for release in releases
                    if not release['draft'] and not release['prerelease']
                    and re.fullmatch(r'server-v[0-9]+\.[0-9]+\.[0-9]+', release['tag_name']))
else:
    raise SystemExit('Too many releases to select the latest server version.')
if versions:
    print(max(versions, key=lambda version: tuple(map(int, version.removeprefix('server-v').split('.')))))
PY
)
        [[ -n "$version" ]] || { echo 'No published stable Automaton server release was found.' >&2; exit 1; }
        printf 'Installing latest stable Automaton server release: %s\n' "$version"
    fi
    [[ "$version" =~ ^server-v[0-9]+\.[0-9]+\.[0-9]+([.-][a-zA-Z0-9.-]+)?$ ]] || { echo 'Specify a published --version server-vX.Y.Z, or use a complete release bundle.' >&2; exit 1; }
    download_dir=$(mktemp -d)
    trap 'rm -rf -- "$download_dir"' EXIT
    release_url="https://github.com/rzvdaniel/automaton/releases/download/$version"
    curl --fail --location --proto '=https' --tlsv1.2 "$release_url/automaton-server.tar.gz" -o "$download_dir/automaton-server.tar.gz"
    curl --fail --location --proto '=https' --tlsv1.2 "$release_url/automaton-server.tar.gz.sha256" -o "$download_dir/automaton-server.tar.gz.sha256"
    (cd "$download_dir" && sha256sum -c automaton-server.tar.gz.sha256)
    tar -xzf "$download_dir/automaton-server.tar.gz" -C "$download_dir"
    bundle_dir="$download_dir/automaton-server"
fi
# Do not replace an existing Docker engine.
ensure_docker_repository() {
    if [[ -z "$docker_apt_distribution" || -z "$VERSION_CODENAME" ]] || ! command -v apt-get >/dev/null; then
        echo "Install Docker Engine and the Docker Compose plugin on $PRETTY_NAME (https://docs.docker.com/engine/install/), then run the installer again." >&2
        exit 1
    fi
    install_packages ca-certificates curl
    install -m 0755 -d /etc/apt/keyrings
    curl --fail --proto '=https' "https://download.docker.com/linux/$docker_apt_distribution/gpg" -o /etc/apt/keyrings/docker.asc
    chmod a+r /etc/apt/keyrings/docker.asc
    printf 'deb [arch=%s signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/%s %s stable\n' "$(dpkg --print-architecture)" "$docker_apt_distribution" "$VERSION_CODENAME" > /etc/apt/sources.list.d/automaton-docker.list
    apt-get update
}
if ! command -v docker >/dev/null; then
    ensure_docker_repository
    apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
    systemctl enable --now docker
fi
docker info >/dev/null
if ! docker compose version >/dev/null; then
    command -v apt-get >/dev/null || { echo 'Install the Docker Compose plugin (https://docs.docker.com/compose/install/linux/), then run the installer again.' >&2; exit 1; }
    if apt-cache show docker-compose-v2 >/dev/null 2>&1; then
        apt-get install -y docker-compose-v2
    else
        if ! apt-cache show docker-compose-plugin >/dev/null 2>&1; then
            ensure_docker_repository
        fi
        apt-get install -y docker-compose-plugin
    fi
    docker compose version >/dev/null
fi
command -v python3 >/dev/null && python3 -c 'import cryptography' 2>/dev/null || install_packages python3 python3-cryptography
if [[ -f "$install_dir/release.env" ]] && ! cmp -s "$bundle_dir/release.env" "$install_dir/release.env"; then
    echo 'A different release is already installed. This command resumes installation; an upgrade requires a separate planned migration.' >&2
    exit 1
fi
if [[ -f "$install_dir/compose.yaml" ]] && ! cmp -s "$bundle_dir/compose.yaml" "$install_dir/compose.yaml"; then
    echo 'The installed Compose file has been modified. Review it before resuming; it was preserved.' >&2
    exit 1
fi
if [[ -f "$install_dir/.env" ]] && ! grep -Fxq "CONFIG_DIR=$config_dir" "$install_dir/.env"; then
    echo 'This installation uses another configuration directory. Existing settings were preserved.' >&2
    exit 1
fi
if [[ -f "$install_dir/release.env" ]] && [[ ! -f "$config_dir/installation.json" || ! -f "$config_dir/appsettings.Production.json" ]]; then
    echo 'Existing installation configuration is missing. Restore the configuration backup; credentials will not be regenerated.' >&2
    exit 1
fi
# A missing release/configuration directory must not cause new credentials to be
# generated against surviving database/key volumes from an older installation.
if [[ ! -f "$install_dir/release.env" ]]; then
    if [[ -n "$(docker ps -aq --filter label=com.docker.compose.project=automaton-server)" || -n "$(docker volume ls -q --filter label=com.docker.compose.project=automaton-server)" ]]; then
        echo 'Existing Automaton containers/volumes were found without this installation manifest. Restore the manifest and credentials from backup.' >&2
        exit 1
    fi
fi
# Do not collide with an unrelated Compose installation or a server already on these ports.
if ! $configure_only && [[ ! -f "$install_dir/release.env" ]]; then
    disk_path="$install_dir"
    while [[ ! -d "$disk_path" ]]; do disk_path=$(dirname -- "$disk_path"); done
    available_kb=$(df -Pk "$disk_path" | awk 'NR==2 {print $4}')
    (( available_kb >= 10485760 )) || { echo 'At least 10 GiB free disk space is required.' >&2; exit 1; }
    if ss -ltnH | awk '{print $4}' | grep -Eq ':(80|443|5671)$'; then
        echo 'Ports 80, 443 and 5671 must be available. Existing services were left running.' >&2
        exit 1
    fi
fi
[[ -n "$domain" ]] || read -r -p 'Base domain (example.com): ' domain
[[ -n "$email" ]] || read -r -p 'Certificate notification email: ' email
if ! $configure_only && [[ -f "$bundle_dir/check_dns.py" ]]; then
    if $unattended; then
        # The records are often added after the server is created: retry until they resolve or the time is up.
        dns_deadline=$((SECONDS + dns_wait_minutes * 60))
        until python3 "$bundle_dir/check_dns.py" "$domain" ${public_ips[@]+"${public_ips[@]}"}; do
            (( SECONDS < dns_deadline )) || { echo "DNS did not resolve within $dns_wait_minutes minutes. Add the records, then run the installer again with the same options." >&2; exit 1; }
            sleep 30
        done
    else
        python3 "$bundle_dir/check_dns.py" "$domain" "${public_ips[@]}"
    fi
fi
# The release contains immutable references for application and infrastructure images.
runner_image=$(python3 - "$bundle_dir/release.env" <<'PY'
import re, sys
required={'API_IMAGE','STUDIO_IMAGE','WORKER_IMAGE','POSTGRES_IMAGE','RABBITMQ_IMAGE','TRAEFIK_IMAGE','RUNNER_IMAGE'}
optional={'STORE_IMAGE','AGE_IMAGE','RESPONDER_IMAGE'}
entries=dict(line.strip().split('=',1) for line in open(sys.argv[1]) if line.strip() and not line.startswith('#'))
if not required <= set(entries) or set(entries) - required - optional or any(not re.fullmatch(r'[a-zA-Z0-9_./:@-]+',v) for v in entries.values()):
    raise SystemExit('Invalid release image manifest.')
if any(not re.fullmatch(r'[a-zA-Z0-9_./:-]+@sha256:[a-f0-9]{64}', value) for value in entries.values()):
    raise SystemExit('Every release image must be pinned by a SHA-256 digest.')
print(entries['RUNNER_IMAGE'])
PY
)
python3 "$bundle_dir/configure.py" --config-dir "$config_dir" --domain "$domain" --email "$email" --tls-mode "$tls_mode" --runner-image "$runner_image" ${cert_file:+--cert-file "$cert_file"} ${key_file:+--key-file "$key_file"}
install -d -m 0755 "$install_dir"
install -m 0600 "$bundle_dir/release.env" "$install_dir/release.env"
install -m 0644 "$bundle_dir/compose.yaml" "$install_dir/compose.yaml"
if [[ -f "$bundle_dir/infrastructure-lines.env" ]]; then install -m 0644 "$bundle_dir/infrastructure-lines.env" "$install_dir/infrastructure-lines.env"; fi
if [[ -f "$bundle_dir/version" ]]; then install -m 0644 "$bundle_dir/version" "$install_dir/version"; fi
if [[ -f "$bundle_dir/update.sh" ]]; then install -m 0700 "$bundle_dir/update.sh" "$install_dir/update.sh"; fi
if [[ -f "$bundle_dir/install.sh" ]]; then install -m 0700 "$bundle_dir/install.sh" "$install_dir/install.sh"; fi
for script in backup.sh restore-check.sh cleanup.sh restore.sh reset-two-factor.sh disable-company-sign-in.sh update-from-request.sh restart-from-request.sh os-update-from-request.sh fail2ban.sh watchdog.py configure.py explain_certificate_failure.py check_dns.py host_security.py; do
    if [[ -f "$bundle_dir/$script" ]]; then install -m 0700 "$bundle_dir/$script" "$install_dir/$script"; fi
done
# The responder container runs as an unprivileged user and bind-mounts this script, so it must be world-readable.
if [[ -f "$bundle_dir/acme_responder.py" ]]; then install -m 0644 "$bundle_dir/acme_responder.py" "$install_dir/acme_responder.py"; fi
if ! $configure_only && [[ -d "$bundle_dir/fail2ban" ]]; then
    { rm -rf -- "$install_dir/fail2ban" && cp -r "$bundle_dir/fail2ban" "$install_dir/fail2ban" && chmod -R go-w "$install_dir/fail2ban"; } \
        || echo 'Warning: the fail2ban files could not be copied.' >&2
fi
# Updates requested from Studio and the CLI: root-only directories and a systemd path unit. The API container mounts them.
if [[ -f "$install_dir/update-from-request.sh" ]] && ! $configure_only; then
    bash "$install_dir/update-from-request.sh" --install-units --install-dir "$install_dir" \
        || { echo "Updates from Studio could not be enabled; nothing was changed. Fix it, then rerun: sudo bash $install_dir/update-from-request.sh --install-units" >&2; exit 1; }
fi
if [[ -f "$install_dir/restart-from-request.sh" ]] && ! $configure_only; then
    bash "$install_dir/restart-from-request.sh" --install-units --install-dir "$install_dir" \
        || echo "Warning: restarting the server from Studio could not be enabled. Run: sudo bash $install_dir/restart-from-request.sh --install-units" >&2
fi
if [[ -f "$install_dir/os-update-from-request.sh" ]] && ! $configure_only; then
    bash "$install_dir/os-update-from-request.sh" --install-units --install-dir "$install_dir" \
        || echo "Warning: installing OS updates from Studio could not be enabled. Run: sudo bash $install_dir/os-update-from-request.sh --install-units" >&2
fi
export CONFIG_DIR="$config_dir"
# Persist only the configuration path alongside the release manifest, for future Compose commands.
printf 'CONFIG_DIR=%s\nBACKUP_DIR=%s/backups\n' "$config_dir" "$install_dir" > "$install_dir/.env"
set_delegated_env
compose=(docker compose --project-directory "$install_dir" --env-file "$install_dir/release.env" --env-file "$install_dir/.env" -f "$install_dir/compose.yaml")
"${compose[@]}" config --quiet
if [[ "$tls_mode" == delegated ]]; then check_port_53; fi
if [[ "$tls_mode" == delegated ]]; then printf 'Delegated TLS: add this one DNS record before the certificate can be issued, and open UDP/TCP port 53: %s\n' "$(python3 -c 'import sys; sys.path.insert(0, sys.argv[1]); import check_dns; print(check_dns.delegation_record(sys.argv[2]))' "$bundle_dir" "$domain")"; fi
printf 'DNS must resolve api.%s, studio.%s, store.%s, apps.%s and *.apps.%s to this server. Allow inbound TCP 80, 443 and 5671.\n' "$domain" "$domain" "$domain" "$domain" "$domain"
if $configure_only; then
    echo 'Configuration prepared. No services were started.'
    exit 0
fi
# pull-retry:begin
pull_images() { # 3 tries in total (2 retries) a few seconds apart; a registry that stays unreachable stops the install at once (#2014)
    local try
    for try in 1 2 3; do
        "${compose[@]}" pull && return 0
        (( try == 3 )) || { echo "Image download failed (try $try of 3); trying again." >&2; sleep "${PULL_RETRY_WAIT_SECONDS:-10}"; }
    done
    echo 'Error: image download failed after 3 tries. Check that this server can reach the image registry, then run the install again.' >&2
    return 1
}
# pull-retry:end
pull_images
certificate_attempt_started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
traefik_before=$("${compose[@]}" ps -q traefik 2>/dev/null || true)
"${compose[@]}" up -d --wait --wait-timeout 600
# On a rerun Traefik keeps running and does not retry a refused certificate (for example after Let's Encrypt's limit lifted).
# A Traefik that `up` just recreated retries by itself, so only restart one that kept running.
if [[ -n "$traefik_before" && "$traefik_before" == "$("${compose[@]}" ps -q traefik 2>/dev/null)" ]] \
    && ! { curl --silent --retry 2 --retry-delay 5 --retry-all-errors --max-time 15 --output /dev/null "https://api.$domain/health" \
        && curl --silent --retry 2 --retry-delay 5 --retry-all-errors --max-time 15 --output /dev/null "https://studio.$domain/"; } 2>/dev/null; then
    echo 'HTTPS is not answering yet; restarting Traefik so it requests the certificates again.'
    "${compose[@]}" restart traefik
    certificate_attempt_started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
fi
# Validate actual public HTTPS/API routing as well as container health.
verify_https
if ! $unattended && $connect_runner && [[ -z "$admin_email" ]] && ! $quiet && [[ -t 0 ]] \
    && ! curl --silent --max-time 15 "https://api.$domain/api/install/status" 2>/dev/null | grep -q '"installationComplete" *: *true'; then
    read -r -p 'Administrator email (connects a Runner named main on this server; leave empty to skip): ' admin_email
fi
# Create the first administrator with a password nobody sees, then a one-time link where they choose their own, and connect Runner main.
if $unattended || { $connect_runner && [[ -n "$admin_email" ]]; }; then
    install -m 0700 /dev/stdin "$install_dir/admin-link.py" <<'PYLINK'
import json, os, secrets, sys, urllib.request
domain, config_dir, email, out = sys.argv[1:5]
api = f'https://api.{domain}/api/install'
def post(path, body):
    token = open(f'{config_dir}/secrets/setup-token').read().strip()  # re-read: it changes once the administrator exists
    request = urllib.request.Request(api + path, json.dumps(body).encode(), {'Content-Type': 'application/json', 'X-Automaton-Setup-Token': token})
    with urllib.request.urlopen(request, timeout=60) as response:
        return json.loads(response.read() or b'{}')
status = json.load(urllib.request.urlopen(api + '/status', timeout=30))
if not status.get('installationComplete'):
    post('', {'name': 'Administrator', 'email': email, 'password': 'Aa1!' + secrets.token_urlsafe(24)})  # never stored or printed
link = post('/password-link', {'email': email})
with os.fdopen(os.open(out, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), 'w') as f:
    f.write(f"Open this link once to choose the administrator password (valid 30 minutes, until {link['expiresAt']}):\n{link['url']}\n\n"
            f"A new link (this one stops working): sudo python3 {__file__} {domain} {config_dir} {email} {out}\n")
PYLINK
    link_file=/root/automaton-admin-link.txt
    if python3 "$install_dir/admin-link.py" "$domain" "$config_dir" "$admin_email" "$link_file"; then
        printf 'The administrator %s was created. The one-time password link is in %s (root only).\n' "$admin_email" "$link_file"
    else
        echo "The administrator or the password link could not be made (an older release has no password link). If https://studio.$domain/install still asks for a setup token, read it with: sudo cat $config_dir/secrets/setup-token. Otherwise run again: sudo python3 $install_dir/admin-link.py $domain $config_dir $admin_email $link_file" >&2
    fi
    if [[ -f "$link_file" ]] && $connect_runner; then
        install -m 0700 /dev/stdin "$install_dir/connect-runner.py" <<'PYRUN'
import json, os, subprocess, sys, tempfile, time, urllib.parse, urllib.request
domain, config_dir, email, name = sys.argv[1:5]
api = f'https://api.{domain}/api/install/runner-installation'
def call(url, body=None):
    token = open(f'{config_dir}/secrets/setup-token').read().strip()
    request = urllib.request.Request(url, json.dumps(body).encode() if body else None, {'Content-Type': 'application/json', 'X-Automaton-Setup-Token': token})
    with urllib.request.urlopen(request, timeout=60) as response:
        return json.loads(response.read() or b'{}')
made = call(api, {'email': email, 'runnerName': name})
fd, path = tempfile.mkstemp()
try:
    with os.fdopen(fd, 'w') as f:
        f.write(made['installationCommand'] + '\n')  # holds a one-time enrollment secret: never printed
    run = subprocess.run(['sh', path], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True, timeout=900)
finally:
    os.unlink(path)
if run.returncode:
    sys.exit(f'The Runner container could not be started (exit {run.returncode}); run the Runner install by hand to see why')
status_url = f"{api}/{urllib.parse.quote(made['installationId'])}?email={urllib.parse.quote(email)}"
deadline = time.time() + 300
while time.time() < deadline:
    try:
        if call(status_url).get('status') == 'RunnerConnected':
            print(f'Runner {name} connected')
            sys.exit(0)
    except OSError:
        pass  # a busy moment (including HTTP errors): try again until the time is up
    time.sleep(5)
sys.exit(f'Runner {name} did not connect within 5 minutes')
PYRUN
        if python3 "$install_dir/connect-runner.py" "$domain" "$config_dir" "$admin_email" main; then :
        else echo "Runner main could not be connected. In Studio open Runners > Install, or run: sudo automaton runners install --name main --local --yes" >&2; fi
    fi
fi
# Once the first administrator exists the file holds a new value that only root should use: never print it.
setup_complete=$(curl --silent --max-time 15 "https://api.$domain/api/install/status" 2>/dev/null \
    | python3 -c 'import json,sys; print("yes" if json.load(sys.stdin).get("installationComplete") else "no")' 2>/dev/null || echo unknown)
if [[ "$setup_complete" == yes ]]; then
    printf '\nHTTPS certificates are ready. The first administrator already exists, so no setup link is printed. Create a one-time password link with: sudo automaton server password-link --email <admin email>\n'
elif [[ "$setup_complete" == unknown ]] || $quiet; then
    printf '\nHTTPS certificates are ready. The setup link is not printed (--quiet). Open https://studio.%s/install and read the token with sudo cat %s/secrets/setup-token.\n' "$domain" "$config_dir"
else
    setup_token=$(tr -d '\r\n' < "$config_dir/secrets/setup-token")
    printf '\nHTTPS certificates are ready. Open the first-administrator setup link:\nhttps://studio.%s/install#token=%s\n' "$domain" "$setup_token"
    printf 'For an older release that cannot open the link, visit https://studio.%s/install and read the token with sudo cat %s/secrets/setup-token.\n' "$domain" "$config_dir"
fi
printf 'After the first administrator and Runner connect, Server Console (called Server Keeper in Studio) is installed from the official catalog and started, with its permissions approved; Home says so. Website Monitor, Heartbeat and the other apps are not installed; install them from the catalog when you need them. To opt out before connecting a Runner, set Catalog.InstallEssentialsOnFirstRunner to false in %s/appsettings.Production.json and restart the API. Remove an unwanted app from its Settings > Danger Zone.\n' "$config_dir"
# Nightly database and key backups are on by default; take the first one now.
if [[ -f "$install_dir/backup.sh" ]]; then
    # The backup key is never printed: setup shows it to the first administrator.
    bash "$install_dir/backup.sh" --install-dir "$install_dir" --install-timer && bash "$install_dir/backup.sh" --install-dir "$install_dir" \
        || echo "Warning: nightly backups could not be enabled. Run: sudo bash $install_dir/backup.sh --install-timer" >&2
fi
if [[ -f "$install_dir/cleanup.sh" ]]; then
    bash "$install_dir/cleanup.sh" --install-dir "$install_dir" --remove-timer \
        || echo "Warning: the old host cleanup timer could not be removed. Run: sudo bash $install_dir/cleanup.sh --remove-timer" >&2
fi
# Scanners and password guessers are banned at the firewall by default (best effort: the install is complete without it).
if [[ -f "$install_dir/fail2ban.sh" && -d "$install_dir/fail2ban" ]]; then
    bash "$install_dir/fail2ban.sh" --install-dir "$install_dir" \
        || echo "Warning: fail2ban could not be set up. Run: sudo bash $install_dir/fail2ban.sh" >&2
fi
# SSH passwords and ports open to the internet: asks before fixing; unattended or quiet runs only warn (best effort).
if [[ -f "$install_dir/host_security.py" ]]; then
    host_security_args=(); [[ "$tls_mode" == delegated ]] && host_security_args+=(--allow-port 53)
    if $unattended || $quiet; then host_security_args+=(--yes); fi
    python3 "$install_dir/host_security.py" ${host_security_args[@]+"${host_security_args[@]}"} \
        || echo "Warning: the SSH and firewall check could not run. Run: sudo python3 $install_dir/host_security.py" >&2
fi
# Alerts when the containers, the data or the backup are missing (best effort: the install is complete without it).
if [[ -f "$install_dir/watchdog.py" ]]; then
    python3 "$install_dir/watchdog.py" --install-units --install-dir "$install_dir" \
        || echo "Warning: the watchdog could not be enabled. Run: sudo python3 $install_dir/watchdog.py --install-units" >&2
fi
if $quiet; then
    printf 'For AI agents: never print the password, the setup token or the backup key. Finish with: sudo automaton server password-link --email <admin email>, and give the user only that link. Tell the user that after creating the password, setup shows the backup key and asks them to save it.\n'
fi
printf 'The backup key is not shown here: setup shows it to the first administrator after the password is created.\n'
printf 'Backups: nightly database and key backups are kept in %s/backups/nightly. Also enable your provider'"'"'s server backups (snapshots) and copy %s off-host.\n' "$install_dir" "$config_dir"
