#!/usr/bin/env bash
# Upgrade a standalone Automaton server from a checksum-verified release bundle.
set -euo pipefail
umask 077

install_dir=/opt/automaton-server
config_dir=/etc/automaton
backup_root=''
version=''
bundle_archive=''
bundle_checksum=''
keep_backups=3
allow_downgrade=false
custom_options=false
while (($#)); do
    case "$1" in
        --version) version="${2:?Missing release version}"; shift 2 ;;
        --bundle) custom_options=true; bundle_archive="${2:?Missing release bundle}"; shift 2 ;;
        --checksum) custom_options=true; bundle_checksum="${2:?Missing checksum}"; shift 2 ;;
        --install-dir) custom_options=true; install_dir="${2:?Missing installation directory}"; shift 2 ;;
        --config-dir) custom_options=true; config_dir="${2:?Missing configuration directory}"; shift 2 ;;
        --backup-dir) custom_options=true; backup_root="${2:?Missing backup directory}"; shift 2 ;;
        --keep-backups) custom_options=true; keep_backups="${2:?Missing number of backups to keep}"; shift 2 ;;
        --allow-downgrade) custom_options=true; allow_downgrade=true; shift ;;
        --help) echo 'Usage: sudo bash update-automaton.sh [--version server-vX.Y.Z] [--bundle automaton-server.tar.gz --checksum automaton-server.tar.gz.sha256] [--install-dir PATH] [--config-dir PATH] [--backup-dir PATH] [--keep-backups N] [--allow-downgrade]'; echo 'Without --version, selects the latest stable published server distribution. Offline bundles require --version.'; echo 'After a successful update, keeps the newest N update backups (default 3) and removes the previous release application images.'; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 1 ;;
    esac
done
# A limited account (for example the production deploy user) may hold a sudo rule for this script. Through sudo it may
# only use the forms the update flow uses (no options, --version): paths, offline bundles and --allow-downgrade are for
# a root shell or an administrator whose sudo rights are unrestricted (`sudo -l` lists `ALL`). The updater's own re-run
# from the verified bundle is exempt; sudo strips that variable from a limited account's environment.
if [[ -n "${SUDO_USER:-}" && "$SUDO_USER" != root && -z "${AUTOMATON_UPDATER_FROM_BUNDLE:-}" ]] && $custom_options; then
    if ! /usr/bin/sudo -n -l -U "$SUDO_USER" 2>/dev/null | grep -Eq '^[[:space:]]*\([^)]*\)[[:space:]]+((NO)?PASSWD:|SETENV:|NOSETENV:)*[[:space:]]*ALL[[:space:]]*$'; then
        echo 'Run the updater with --bundle, --checksum, --install-dir, --config-dir, --backup-dir, --keep-backups or --allow-downgrade from a root shell or an administrator account, not through sudo from a limited account.' >&2; exit 1
    fi
fi
[[ $EUID == 0 ]] || { echo 'Run the updater with sudo.' >&2; exit 1; }
[[ -n "$version" || -z "$bundle_archive" ]] || { echo 'Specify --version when using an offline bundle.' >&2; exit 1; }
[[ -z "$version" || "$version" =~ ^server-v[0-9]+\.[0-9]+\.[0-9]+([.-][a-zA-Z0-9.-]+)?$ ]] || { echo 'Specify --version server-vX.Y.Z.' >&2; exit 1; }
for dir in "$install_dir" "$config_dir"; do
    [[ "$dir" =~ ^/[a-zA-Z0-9_./-]+$ && "$dir" != / && ! -L "$dir" ]] || { echo 'Use absolute, non-symlink installation and configuration directories.' >&2; exit 1; }
done
backup_root=${backup_root:-$install_dir/backups}
[[ "$backup_root" =~ ^/[a-zA-Z0-9_./-]+$ && "$backup_root" != / && ! -L "$backup_root" ]] || { echo 'Use an absolute, non-symlink backup directory.' >&2; exit 1; }
[[ "$(realpath -m "$backup_root")" != "$(realpath -m "$config_dir")"* ]] || { echo 'Keep backups outside the live configuration directory.' >&2; exit 1; }
[[ -z "$bundle_archive" || -n "$bundle_checksum" ]] || { echo 'An offline bundle needs --checksum.' >&2; exit 1; }
[[ -n "$bundle_archive" || -z "$bundle_checksum" ]] || { echo '--checksum needs --bundle.' >&2; exit 1; }
[[ "$keep_backups" =~ ^[1-9][0-9]*$ ]] || { echo '--keep-backups must be 1 or more.' >&2; exit 1; }

exec 9>/run/lock/automaton-install.lock
flock -w "${AUTOMATON_LOCK_WAIT_SECONDS:-60}" 9 || { echo 'Another installation or update is running.' >&2; exit 1; }
for file in "$install_dir/release.env" "$install_dir/compose.yaml" "$install_dir/.env" "$config_dir/installation.json" "$config_dir/appsettings.Production.json"; do
    [[ -f "$file" && ! -L "$file" ]] || { echo "Existing installation is incomplete: $file. Restore it from backup." >&2; exit 1; }
done
grep -Fxq "CONFIG_DIR=$config_dir" "$install_dir/.env" || { echo 'The installation uses another configuration directory.' >&2; exit 1; }
if ! grep -q '^BACKUP_DIR=' "$install_dir/.env"; then printf 'BACKUP_DIR=%s/backups\n' "$install_dir" >> "$install_dir/.env"; fi
command -v docker >/dev/null && docker compose version >/dev/null && docker info >/dev/null
command -v python3 >/dev/null && command -v curl >/dev/null && command -v sha256sum >/dev/null
if [[ -z "$version" ]]; then
    version=$(python3 - <<'PY'
import json, re, urllib.request
versions = []
for page in range(1, 100):
    url = f'https://api.github.com/repos/rzvdaniel/automaton/releases?per_page=100&page={page}'
    request = urllib.request.Request(url, headers={'User-Agent': 'automaton-server-updater'})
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
    [[ -n "$version" ]] || { echo 'No published stable server release was found.' >&2; exit 1; }
    printf 'Updating to latest stable Automaton server release: %s\n' "$version"
fi

working=$(mktemp -d)
trap 'rm -rf -- "$working"' EXIT
if [[ -z "$bundle_archive" ]]; then
    image="ghcr.io/rzvdaniel/automaton-server-distribution:$version"
    docker pull "$image"
    distribution=$(docker create "$image")
    trap 'docker rm "$distribution" >/dev/null; rm -rf -- "$working"' EXIT
    docker cp "$distribution:/automaton-server.tar.gz" "$working/automaton-server.tar.gz"
    docker cp "$distribution:/automaton-server.tar.gz.sha256" "$working/automaton-server.tar.gz.sha256"
    docker rm "$distribution" >/dev/null
    trap 'rm -rf -- "$working"' EXIT
else
    [[ -f "$bundle_archive" && -f "$bundle_checksum" ]] || { echo 'Bundle or checksum file is missing.' >&2; exit 1; }
    cp -- "$bundle_archive" "$working/automaton-server.tar.gz"
    cp -- "$bundle_checksum" "$working/automaton-server.tar.gz.sha256"
fi
python3 - "$working/automaton-server.tar.gz.sha256" <<'PY'
import re, sys
if not re.fullmatch(r'[a-fA-F0-9]{64}  automaton-server\.tar\.gz\n?', open(sys.argv[1]).read()):
    raise SystemExit('Invalid release checksum file.')
PY
(cd "$working" && sha256sum -c automaton-server.tar.gz.sha256)
python3 - "$working/automaton-server.tar.gz" "$working" <<'PY'
import pathlib, sys, tarfile

def extract(archive, destination, members=None):
    # tarfile filter= exists only from Python 3.11.4; members were validated above (regular files and directories only).
    try:
        archive.extractall(destination, members=members, filter='data')
    except TypeError:
        for member in (members if members is not None else archive.getmembers()):
            member.mode &= 0o755
            member.uid = member.gid = 0
            member.uname = member.gname = ''
        archive.extractall(destination, members=members)
with tarfile.open(sys.argv[1], 'r:gz') as archive:
    for member in archive.getmembers():
        parts = pathlib.PurePosixPath(member.name).parts
        if not parts or parts[0] != 'automaton-server' or '..' in parts or not (member.isdir() or member.isfile()):
            raise SystemExit('Invalid release bundle entry.')
    extract(archive, sys.argv[2])
PY
bundle="$working/automaton-server"
[[ -f "$bundle/release.env" && -f "$bundle/compose.yaml" && -f "$bundle/version" && -f "$bundle/update.sh" && -f "$bundle/install.sh" ]] || { echo 'The release bundle is incomplete.' >&2; exit 1; }
# A candidate (server-vX.Y.Z-candidate) is the same bundle published under a tag the newest-stable pick never matches,
# so a release can be installed and checked before it becomes the stable one (#1906). The bundle names the real version.
version=${version%-candidate}
[[ "$(cat "$bundle/version")" == "$version" ]] || { echo 'Release version does not match the bundle.' >&2; exit 1; }
# Continue with the verified release's own updater, so changes to the update procedure itself
# apply in this update instead of the next one. It reuses this verified bundle offline.
if [[ -z "${AUTOMATON_UPDATER_FROM_BUNDLE:-}" ]] && ! cmp -s "$bundle/update.sh" "${BASH_SOURCE[0]}"; then
    echo "Continuing with the $version updater."
    exec env AUTOMATON_UPDATER_FROM_BUNDLE=1 bash "$bundle/update.sh" --version "$version" \
        --bundle "$working/automaton-server.tar.gz" --checksum "$working/automaton-server.tar.gz.sha256" \
        --install-dir "$install_dir" --config-dir "$config_dir" --backup-dir "$backup_root" --keep-backups "$keep_backups" $($allow_downgrade && echo --allow-downgrade)
fi
# Nightly backups are on by default. Also runs when the release is already installed, so servers whose
# previous updater predates backups get them by running update.sh again. Failures only warn.
ensure_backups() {
    local script
    for script in backup.sh restore-check.sh cleanup.sh restore.sh reset-two-factor.sh disable-company-sign-in.sh; do
        if [[ -f "$bundle/$script" ]]; then install -m 0700 "$bundle/$script" "$install_dir/$script"; fi
    done
    # The nightly cleanup runs in the Runner now: remove the old host timer. Failures only warn.
    if [[ -f "$install_dir/cleanup.sh" ]]; then
        bash "$install_dir/cleanup.sh" --install-dir "$install_dir" --remove-timer \
            || echo "Warning: the old host cleanup timer could not be removed. Run: sudo bash $install_dir/cleanup.sh --remove-timer" >&2
    fi
    [[ -f "$install_dir/backup.sh" ]] || return 0
    if bash "$install_dir/backup.sh" --install-dir "$install_dir" --install-timer \
        && { [[ -s "$config_dir/backup-recipient" && -n "$(bash "$install_dir/backup.sh" --install-dir "$install_dir" --list)" ]] || bash "$install_dir/backup.sh" --install-dir "$install_dir"; }; then
        return 0
    fi
    echo "Warning: nightly backups could not be enabled. Run: sudo bash $install_dir/backup.sh --install-timer" >&2
}
# Updates requested from Studio or the CLI run through a root systemd path unit. Installs its script, directories and
# units; the directories must exist before the API container is recreated with them mounted. Failures only warn.
ensure_update_trigger() {
    if [[ -f "$bundle/update-from-request.sh" ]]; then install -m 0700 "$bundle/update-from-request.sh" "$install_dir/update-from-request.sh"; fi
    [[ -f "$install_dir/update-from-request.sh" ]] || return 0
    bash "$install_dir/update-from-request.sh" --install-units --install-dir "$install_dir" \
        || { echo "Updates from Studio could not be enabled; nothing was changed. Fix it, then rerun: sudo bash $install_dir/update-from-request.sh --install-units" >&2; exit 1; }
    # Restarting the server and installing OS updates from Studio use the same pattern. Failures only warn: updates do not depend on them.
    local name
    for name in restart os-update; do
        if [[ -f "$bundle/$name-from-request.sh" ]]; then install -m 0700 "$bundle/$name-from-request.sh" "$install_dir/$name-from-request.sh"; fi
        [[ -f "$install_dir/$name-from-request.sh" ]] || continue
        bash "$install_dir/$name-from-request.sh" --install-units --install-dir "$install_dir" \
            || echo "Warning: $name from Studio could not be enabled. Run: sudo bash $install_dir/$name-from-request.sh --install-units" >&2
    done
}
# automaton.monster only: the "Deploy production" website step needs a root-owned script, compose file and sudoers line,
# and the deploy key's forced command must allow it. They come from this checksum-verified bundle, never from a download.
# Only a host with a website-green compose container gets them; self-hosted servers are not changed. Failures only warn.
# AUTOMATON_UPDATE_TEST lets the script tests use a temporary root and passwd file.
website_host_root=''
website_passwd=/etc/passwd
if [[ -n "${AUTOMATON_UPDATE_TEST:-}" ]]; then website_host_root=${AUTOMATON_HOST_ROOT:-}; website_passwd=${AUTOMATON_PASSWD_FILE:-/etc/passwd}; fi
put_root_file() {  # source destination mode: replace atomically unless it is already identical, root-owned, with that mode
    local source=$1 destination=$2 mode=$3
    if [[ ! -L "$destination" ]] && cmp -s "$source" "$destination" && [[ "$(stat -c '%a %U:%G' "$destination")" == "$mode root:root" ]]; then return 0; fi
    install -o root -g root -m "$mode" "$source" "$destination.new" && mv -f "$destination.new" "$destination" || { rm -f "$destination.new"; return 1; }
    echo "Installed $destination"
}
website_deploy_user() {  # the one account whose authorized_keys has a key locked to the deploy forced command
    local name home uid matches=()
    while IFS=: read -r name _ uid _ _ home _; do
        [[ "$uid" =~ ^[0-9]+$ && "$uid" != 0 && "$name" =~ ^[a-z_][a-z0-9_-]*$ && -f "$home/.ssh/authorized_keys" ]] || continue
        if grep -Eq '^[^#]*command="/usr/local/bin/automaton-deploy"' "$home/.ssh/authorized_keys"; then matches+=("$name"); fi
    done < "$website_passwd"
    [[ ${#matches[@]} == 1 ]] || return 1
    printf '%s\n' "${matches[0]}"
}
install_website_deploy() {
    local files="$bundle/production-host" bin="$website_host_root/usr/local/bin" lib="$website_host_root/usr/local/lib/automaton"
    local sudoers_dir="$website_host_root/etc/sudoers.d" user
    [[ -f "$files/automaton-deploy-website" && -f "$files/docker-compose.website.yml" && -f "$files/automaton-build-website" && -f "$files/docker-compose.website-build.yml" ]] || return 0
    [[ -n "$(docker ps -aq --filter label=com.docker.compose.service=website-green)" ]] || return 0
    install -d -o root -g root -m 755 "$bin" "$lib" || return 1
    [[ -d "$sudoers_dir" ]] || install -d -o root -g root -m 750 "$sudoers_dir" || return 1  # an existing directory keeps its mode
    put_root_file "$files/automaton-deploy-website" "$bin/automaton-deploy-website" 755 || return 1
    put_root_file "$files/docker-compose.website.yml" "$lib/docker-compose.website.yml" 644 || return 1
    put_root_file "$files/automaton-build-website" "$bin/automaton-build-website" 755 || return 1
    put_root_file "$files/docker-compose.website-build.yml" "$lib/docker-compose.website-build.yml" 644 || return 1
    if ! user=$(website_deploy_user); then
        echo 'No single account has an authorized_keys line locked to /usr/local/bin/automaton-deploy; the sudoers line for the website deploy was not installed.' >&2
        return 1
    fi
    # No argument wildcard (sudo-rs rejects it): the script and the forced command both check the version themselves.
    printf '%s ALL=(root) NOPASSWD: /usr/local/bin/automaton-deploy-website\n%s ALL=(root) NOPASSWD: /usr/local/bin/automaton-build-website\n' "$user" "$user" > "$working/sudoers"
    if ! visudo -cf "$working/sudoers" >/dev/null; then
        echo 'The sudoers line for the website deploy did not validate; it was not installed.' >&2
        return 1
    fi
    put_root_file "$working/sudoers" "$sudoers_dir/automaton-deploy-website" 440 || return 1
    [[ -f "$bin/automaton-deploy" && ! -L "$bin/automaton-deploy" ]] || return 0
    cat > "$working/automaton-deploy" <<'SCRIPT'
#!/usr/bin/env bash
set -euo pipefail
[[ "${SSH_ORIGINAL_COMMAND:-}" =~ ^sudo\ /usr/bin/bash\ /opt/automaton-server/update\.sh\ --version\ server-v[0-9]+\.[0-9]+\.[0-9]+$ \
  || "${SSH_ORIGINAL_COMMAND:-}" =~ ^sudo\ /usr/local/bin/automaton-deploy-website\ [0-9a-f]{40}\ [0-9a-f]{40}\ sha256:[0-9a-f]{64}$ \
  || "${SSH_ORIGINAL_COMMAND:-}" =~ ^sudo\ /usr/local/bin/automaton-build-website\ [0-9]+\.[0-9]+\.[0-9]+$ ]] \
  || { echo "refused"; exit 1; }
exec $SSH_ORIGINAL_COMMAND
SCRIPT
    put_root_file "$working/automaton-deploy" "$bin/automaton-deploy" 755
}
ensure_website_deploy() {
    install_website_deploy || echo 'Warning: the website deploy step could not be set up on this host. Fix it, then rerun the update.' >&2
}
# Releases run on PostgreSQL. An installation that still runs MySQL must not be switched silently:
# its data has to be migrated first, and the old backup and restore scripts stay in place until then.
if grep -q '^MYSQL_IMAGE=' "$install_dir/release.env"; then
    echo 'This installation still runs on MySQL; this release uses PostgreSQL.' >&2
    echo 'Nothing was changed. Migrate the data to PostgreSQL first with migrate-to-postgresql.sh (src/automaton-vue/docs/install.md#move-a-mysql-server-to-postgresql, issue #587), then update.' >&2
    exit 1
fi
if cmp -s "$bundle/release.env" "$install_dir/release.env"; then
    echo 'This release is already installed.'
    ensure_backups
    ensure_update_trigger
    ensure_website_deploy
    exit 0
fi
if [[ -f "$install_dir/version" ]]; then
    current_version=$(cat "$install_dir/version")
    [[ "$current_version" =~ ^server-v[0-9]+\.[0-9]+\.[0-9]+([.-][a-zA-Z0-9.-]+)?$ ]] || { echo 'Installed version marker is invalid.' >&2; exit 1; }
    if $allow_downgrade; then
        dpkg --compare-versions "${version#server-v}" ne "${current_version#server-v}" || { echo 'That release is already installed.' >&2; exit 1; }
    else
        dpkg --compare-versions "${version#server-v}" gt "${current_version#server-v}" || { echo 'Choose a newer server release.' >&2; exit 1; }
    fi
fi
python3 - "$install_dir/release.env" "$bundle/release.env" "$install_dir/infrastructure-lines.env" "$bundle/infrastructure-lines.env" <<'PY'
import os, re, sys
def read(path):
    entries = dict(line.strip().split('=', 1) for line in open(path) if line.strip())
    required = {'API_IMAGE', 'WORKER_IMAGE', 'STUDIO_IMAGE', 'POSTGRES_IMAGE', 'RABBITMQ_IMAGE', 'TRAEFIK_IMAGE', 'RUNNER_IMAGE'}
    # STORE_IMAGE, AGE_IMAGE and RESPONDER_IMAGE were added after the first releases.
    optional = {'STORE_IMAGE', 'AGE_IMAGE', 'RESPONDER_IMAGE'}
    if not required <= set(entries) or set(entries) - required - optional or any(not re.fullmatch(r'[a-zA-Z0-9_./:-]+@sha256:[a-f0-9]{64}', value) for value in entries.values()):
        raise SystemExit('Invalid release image manifest.')
    return entries
old, new = read(sys.argv[1]), read(sys.argv[2])
# The built-in store page was retired (#1931), so STORE_IMAGE may disappear. Nothing else may.
if not set(old) - {'STORE_IMAGE'} <= set(new):
    raise SystemExit('This release removes an image. A reviewed migration is required.')
def read_lines(path):
    if not os.path.isfile(path):
        return None
    return dict(line.strip().split('=', 1) for line in open(path) if '=' in line)
# Every release before the lines file used these lines (#2748).
old_lines = read_lines(sys.argv[3]) or {'POSTGRES': '16', 'RABBITMQ': '4', 'TRAEFIK': '3'}
new_lines = read_lines(sys.argv[4])
for name in ('POSTGRES_IMAGE', 'RABBITMQ_IMAGE', 'TRAEFIK_IMAGE'):
    if old[name] == new[name]:
        continue
    key = name.removesuffix('_IMAGE')
    if new_lines is None:
        raise SystemExit(f'{name} changed. A reviewed infrastructure migration is required.')
    if key in ('POSTGRES', 'RABBITMQ') and old_lines.get(key) != new_lines.get(key):
        raise SystemExit(f'{name} changed to another major version. A reviewed infrastructure migration is required.')
    if key == 'TRAEFIK' and old_lines.get(key) != new_lines.get(key):
        raise SystemExit(f'{name} changed to another version line. A reviewed infrastructure migration is required.')
PY

old_compose=(docker compose --project-directory "$install_dir" --env-file "$install_dir/release.env" --env-file "$install_dir/.env" -f "$install_dir/compose.yaml")
new_compose=(docker compose --project-directory "$install_dir" --env-file "$bundle/release.env" --env-file "$install_dir/.env" -f "$bundle/compose.yaml")
# Services owned by the release, without operator override additions such as sidecars.
old_release_services=$("${old_compose[@]}" config --services)
new_release_services=$("${new_compose[@]}" config --services)
override="$install_dir/compose.override.yaml"
if [[ -e "$override" || -L "$override" ]]; then
    [[ -f "$override" && ! -L "$override" ]] || { echo 'The installation Compose override must be a regular, non-symlink file.' >&2; exit 1; }
    old_compose+=(-f "$override")
    new_compose+=(-f "$override")
fi
"${old_compose[@]}" config --format json > "$working/old-compose.json"
"${new_compose[@]}" config --format json > "$working/new-compose.json"
# Releases may add or change application services. Infrastructure, persistent volumes,
# secrets and networks must stay identical; those changes need a reviewed migration.
python3 - "$working/old-compose.json" "$working/new-compose.json" "$config_dir" <<'PY'
import json, sys
old, new = (json.load(open(path)) for path in sys.argv[1:3])
config_dir = sys.argv[3].rstrip('/')
infrastructure = ('postgres', 'rabbitmq', 'traefik')
old_services, new_services = old.get('services', {}), new.get('services', {})
# The built-in store page was retired (#1931): store.<domain> is now answered by the API. Nothing else may disappear.
if not set(old_services) - {'store'} <= set(new_services):
    raise SystemExit('This release removes a service. A reviewed migration is required.')
# Reviewed Traefik changes. Each entry names environment variables a release may add; they must be new
# (absent in the installed release) and nothing else in the service may differ.
#  - HTTPREQ_* (#893): hand DNS challenges to the acme-responder; used only in delegated TLS mode.
#  - certs mount (#1795): one added read-only bind of <config dir>/certs at /etc/traefik/certs, for --tls-mode custom.
reviewed_traefik_environment = ('HTTPREQ_ENDPOINT', 'HTTPREQ_USERNAME', 'HTTPREQ_PASSWORD')
def reviewed_certs_mount(volume):
    return (isinstance(volume, dict) and volume.get('type') == 'bind' and volume.get('read_only') is True
            and volume.get('source') == config_dir + '/certs' and volume.get('target') == '/etc/traefik/certs')
def comparable(name, service):
    if not isinstance(service, dict):
        return service
    service = {key: value for key, value in service.items() if key != 'image'}
    if name != 'traefik':
        return service
    environment = dict(service.get('environment') or {})
    service['environment'] = {key: value for key, value in environment.items() if key not in reviewed_traefik_environment}
    if 'volumes' in service:
        service['volumes'] = [volume for volume in service['volumes'] if not reviewed_certs_mount(volume)]
        if not service['volumes']:
            del service['volumes']
    return service
for name in infrastructure:
    old_service, new_service = old_services.get(name), new_services.get(name)
    if name == 'traefik' and isinstance(old_service, dict):
        old_environment = old_service.get('environment') or {}
        for key in reviewed_traefik_environment:
            if key in old_environment and old_environment[key] != (new_service or {}).get('environment', {}).get(key):
                raise SystemExit(f'This release changes {name}. A reviewed infrastructure migration is required.')
    if comparable(name, old_service) != comparable(name, new_service):
        raise SystemExit(f'This release changes {name}. A reviewed infrastructure migration is required.')
for section in ('volumes', 'secrets', 'networks'):
    if old.get(section) != new.get(section):
        raise SystemExit(f'This release changes Compose {section}. A reviewed migration is required.')
PY
changed_infrastructure=()
for service in postgres rabbitmq traefik; do
    image_name="${service^^}_IMAGE"
    [[ "$(grep -m1 "^$image_name=" "$install_dir/release.env")" == "$(grep -m1 "^$image_name=" "$bundle/release.env")" ]] || changed_infrastructure+=("$service")
done
if (( ${#changed_infrastructure[@]} )); then
    echo "Pulling new infrastructure images (${changed_infrastructure[*]}) before anything changes."
    "${new_compose[@]}" pull "${changed_infrastructure[@]}" || { echo 'Infrastructure images could not be pulled; nothing was changed.' >&2; exit 1; }
fi
application_services=()
for service in $new_release_services; do
    [[ " postgres rabbitmq traefik " == *" $service "* ]] || application_services+=("$service")
done
compose_project=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1])).get("name", "automaton-server"))' "$working/old-compose.json")
point_service() { python3 "$bundle/configure.py" --config-dir "$config_dir" --project "$compose_project" --point-service "$1" "$2" >/dev/null; }
container_name() { docker inspect -f '{{.Name}}' "$1" | tr -d /; }
server_container() {
    local project fixed
    read -r project fixed < <("${old_compose[@]}" --profile '*' config --format json | python3 -c 'import json, sys; config = json.load(sys.stdin); print(config.get("name", "automaton-server"), config["services"].get(sys.argv[1], {}).get("container_name", ""))' "$1")
    docker ps -a --no-trunc --filter "label=com.docker.compose.service=$1" --format '{{.ID}} {{.Names}}' \
        | awk -v fixed="$fixed" -v pattern="^$project-$1-[0-9]+$" '(fixed != "" ? $2 == fixed : $2 ~ pattern) && !found++ { print $1 }'
}
own_containers() {
    local id
    while read -r id; do
        [[ ! "$(container_name "$id")" =~ ^$compose_project-$1-[0-9]+$ ]] || echo "$id"
    done
}
traefik_reload_seconds=${AUTOMATON_TRAEFIK_RELOAD_SECONDS:-5}
keep_one() {
    local service=$1 all running keep extra image
    all=$("${old_compose[@]}" ps -aq "$service" | own_containers "$service")
    [[ "$all" == *$'\n'* ]] || return 0
    running=$("${old_compose[@]}" ps -q "$service" | own_containers "$service")
    [[ -n "$running" ]] || return 0
    echo "Removing the second $service container of an interrupted update."
    image=$(grep -m1 "^${service^^}_IMAGE=" "$install_dir/release.env" | cut -d= -f2-)
    keep=$(xargs docker inspect -f '{{.Config.Image}} {{.Created}} {{.Id}}' <<< "$running" \
        | awk -v image="$image" '{ print ($1 == image ? 0 : 1), $2, $3 }' | sort | head -n 1 | cut -d' ' -f3)
    point_service "$service" "$(container_name "$keep")"
    sleep "$traefik_reload_seconds"
    mapfile -t extra < <(grep -vxF "$keep" <<< "$all")
    docker rm -f "${extra[@]}" >/dev/null
    point_service "$service" "$service"
}
rm -f "$config_dir/dynamic/next-api.yml"
keep_one studio
keep_one api
old_store_container=$("${old_compose[@]}" ps -q store 2>/dev/null || true)
old_application_services=()
for service in $old_release_services; do
    [[ " postgres rabbitmq traefik " == *" $service "* ]] || old_application_services+=("$service")
done
for service in $old_release_services; do
    container=$("${old_compose[@]}" ps -q "$service")
    [[ -n "$container" && "$(docker inspect -f '{{.State.Running}}' "$container")" == true ]] || { echo "$service is not running; repair the installation before updating." >&2; exit 1; }
done
# Each Runner image update leaves the previous digest behind as an untagged image that
# `docker image prune` keeps. Before the free-space check, remove untagged Runner images that no
# container uses. The newest one is kept for rollback, as are the images the installed and new
# releases pin; docker refuses to remove an image a container (even a stopped one) still uses.
runner_ref=$(grep -m1 '^RUNNER_IMAGE=' "$install_dir/release.env" 2>/dev/null | cut -d= -f2- || true)
if [[ -n "$runner_ref" ]]; then
    runner_repository=${runner_ref%%@*}
    runner_repository=${runner_repository%:*}
    protected_ids=" "
    for pinned in "$runner_ref" "$(grep -m1 '^RUNNER_IMAGE=' "$bundle/release.env" 2>/dev/null | cut -d= -f2- || true)"; do
        [[ -z "$pinned" ]] || protected_ids+="$(docker image inspect -f '{{.Id}}' "$pinned" 2>/dev/null || true) "
    done
    # Sort candidates by creation time (newest first) instead of trusting the listing order.
    candidates=$(docker image ls --no-trunc --format '{{.ID}} {{.Repository}} {{.Tag}}' 2>/dev/null         | while read -r image_id image_repository image_tag; do
            [[ "$image_repository" == "$runner_repository" && "$image_tag" == '<none>' ]] || continue
            docker image inspect -f '{{.Created}} {{.Id}}' "$image_id" 2>/dev/null || true
        done | sort -r || true)
    kept_newest_untagged=0
    while read -r _created full_id; do
        [[ -n "$full_id" && "$protected_ids" != *" $full_id "* ]] || continue
        if (( kept_newest_untagged == 0 )); then kept_newest_untagged=1; continue; fi
        docker image rm "$full_id" >/dev/null 2>&1 && echo "Removed unused Runner image: $full_id" || echo "Kept Runner image (in use or not removable): $full_id"
    done <<< "$candidates"
fi
disk_path=$backup_root
while [[ ! -d "$disk_path" ]]; do disk_path=$(dirname -- "$disk_path"); done
available_kb=$(df -Pk "$disk_path" | awk 'NR==2 {print $4}')
if (( available_kb < 10485760 )); then
    # Short on space: free what Docker can rebuild or pull again (unused images, build cache) and check again.
    # Never volumes, images of existing containers or the backups. Unused images go too, including rollback ones (pull them again).
    echo 'Less than 10 GiB free: removing unused Docker images and build cache.'
    docker image prune -a -f >/dev/null 2>&1 || echo 'Warning: could not remove unused images.' >&2
    docker builder prune -a -f >/dev/null 2>&1 || echo 'Warning: could not remove build cache.' >&2
    after_kb=$(df -Pk "$disk_path" | awk 'NR==2 {print $4}')
    echo "Freed $(( (after_kb - available_kb) / 1024 )) MiB; $(( after_kb / 1048576 )) GiB free now."
    available_kb=$after_kb
fi
if (( available_kb < 10485760 )); then
    echo 'At least 10 GiB free disk space is required before updating, even after removing unused Docker images and build cache.' >&2
    echo 'What uses the disk:' >&2
    docker system df >&2 || true
    echo "Backups in $backup_root: $(du -sh "$backup_root" 2>/dev/null | cut -f1)" >&2
    exit 1
fi

domain=$(python3 - "$config_dir/installation.json" <<'PY'
import json, sys
print(json.load(open(sys.argv[1]))['domain'])
PY
)
curl --fail --silent --show-error "https://studio.$domain/api/install/status" | python3 -c 'import json,sys; assert json.load(sys.stdin)["installationComplete"]'

install -d -m 0700 "$backup_root"
backup=$(mktemp -d "$backup_root/$version-$(date -u +%Y%m%dT%H%M%SZ)-XXXXXX")
echo "Creating protected recovery backup at $backup"
cp -p "$install_dir/release.env" "$install_dir/compose.yaml" "$install_dir/.env" "$backup/"
[[ ! -f "$override" ]] || cp -p "$override" "$backup/compose.override.yaml"
[[ ! -f "$install_dir/version" ]] || cp -p "$install_dir/version" "$backup/previous-version"
[[ ! -f "$install_dir/update.sh" ]] || cp -p "$install_dir/update.sh" "$backup/previous-update.sh"
[[ ! -f "$install_dir/install.sh" ]] || cp -p "$install_dir/install.sh" "$backup/previous-install.sh"
tar -C "$(dirname "$config_dir")" -czf "$backup/config.tar.gz" "$(basename "$config_dir")"
api_container=$(server_container api)
worker_container=$(server_container worker)
docker cp "$api_container:/app/data-protection-keys/." - | gzip > "$backup/api-keys.tar.gz"
docker cp "$worker_container:/app/data-protection-keys/." - | gzip > "$backup/worker-keys.tar.gz"
docker cp "$api_container:/app/AppData/." - | gzip > "$backup/api-data.tar.gz"
# Applied EF migrations before the update; a different count afterwards means a migration ran and the database must be restored on rollback.
migration_count() { "$@" exec -T postgres psql -U automaton -d automaton -tAc 'SELECT count(*) FROM "__EFMigrationsHistory"' < /dev/null 2>/dev/null | tr -d '[:space:]' || true; }
migrations_before=$(migration_count "${old_compose[@]}")
"${old_compose[@]}" exec -T postgres pg_dump -U automaton -d automaton --format=custom --compress=6 < /dev/null > "$backup/database.dump"
"${old_compose[@]}" exec -T postgres pg_restore --list < "$backup/database.dump" > /dev/null || { echo 'Database backup did not complete.' >&2; exit 1; }
for archive in config api-keys worker-keys api-data; do tar -tzf "$backup/$archive.tar.gz" >/dev/null; done
(cd "$backup" && sha256sum release.env compose.yaml .env config.tar.gz api-keys.tar.gz worker-keys.tar.gz api-data.tar.gz database.dump > SHA256SUMS && sha256sum -c SHA256SUMS >/dev/null)
if [[ -f "$override" ]]; then
    (cd "$backup" && sha256sum compose.override.yaml >> SHA256SUMS && sha256sum -c SHA256SUMS >/dev/null)
fi
install -d -m 0700 "$config_dir/certs"  # Traefik bind-mounts it read-only (#1795); the installer makes it the same way.
[[ -f "$bundle/configure.py" ]] || { echo 'The release bundle is incomplete: configure.py is missing.' >&2; exit 1; }
echo 'Routing Studio pages such as /apikeys to Studio if missing.'
if ! python3 "$bundle/configure.py" --config-dir "$config_dir" --ensure-studio-paths; then
    echo "Studio route configuration failed; services were not changed. Fix the reported configuration file, or restore it from $backup/config.tar.gz, then rerun the update." >&2
    exit 1
fi
echo 'Adding the custom-domain certificate resolver if missing.'
if ! resolver_output=$(python3 "$bundle/configure.py" --config-dir "$config_dir" --ensure-custom-domain-resolver); then
    echo "Custom-domain resolver configuration failed; services were not changed. Restore it from $backup/config.tar.gz if needed, then rerun the update." >&2
    exit 1
fi
printf '%s\n' "$resolver_output" | grep -v '^RESULT=' || true
restart_traefik=false
if [[ "$resolver_output" == *'RESULT=changed'* ]]; then restart_traefik=true; fi
echo 'Turning on the Traefik access log for fail2ban if missing.'
if ! access_log_output=$(python3 "$bundle/configure.py" --config-dir "$config_dir" --ensure-access-log); then
    echo "Access log configuration failed; services were not changed. Restore it from $backup/config.tar.gz if needed, then rerun the update." >&2
    exit 1
fi
printf '%s\n' "$access_log_output" | grep -v '^RESULT=' || true
if [[ "$access_log_output" == *'RESULT=changed'* ]]; then restart_traefik=true; fi
echo 'Giving remote Runners the public broker address if a private one is set.'
if ! broker_output=$(python3 "$bundle/configure.py" --config-dir "$config_dir" --ensure-runner-broker-host); then
    echo "Runner broker configuration failed; services were not changed. Restore it from $backup/config.tar.gz if needed, then rerun the update." >&2
    exit 1
fi
printf '%s\n' "$broker_output" | grep -v '^RESULT=' || true
old_runner_image=$(grep -m1 '^RUNNER_IMAGE=' "$install_dir/release.env" | cut -d= -f2-)
new_runner_image=$(grep -m1 '^RUNNER_IMAGE=' "$bundle/release.env" | cut -d= -f2-)
studio_untouched=false
recreate=()
traefik_recreate=()
[[ "$restart_traefik" != true ]] || traefik_recreate=(--force-recreate)  # Traefik reads traefik.yml only at start.
[[ "$restart_traefik" == true || "$broker_output" == *'RESULT=changed'* ]] && recreate=(--force-recreate)  # API reads the settings file only at startup.
if [[ "$old_runner_image" != "$new_runner_image" ]]; then
    [[ -f "$bundle/configure.py" ]] || { echo 'The release bundle is incomplete: configure.py is missing.' >&2; exit 1; }
    # Only new Runner installations use this image; running Runners are not changed.
    if ! python3 "$bundle/configure.py" --config-dir "$config_dir" --update-runner-image "$old_runner_image" "$new_runner_image"; then
        echo "Runner image configuration failed; services were not changed. Restore it from $backup/config.tar.gz if needed, then rerun the update." >&2
        exit 1
    fi
    recreate=(--force-recreate)  # API reads the updated settings file only at startup.
fi
ensure_update_trigger
echo 'Backup verified. Pulling release images.'
"${new_compose[@]}" pull "${application_services[@]}"
echo "Updating ${application_services[*]}."
public_checks_pass() {
    curl --fail --silent --show-error --retry 12 --retry-delay 5 --retry-all-errors "https://studio.$domain/api/install/status" | python3 -c 'import json,sys; assert json.load(sys.stdin)["installationComplete"]' \
        && api_health=$(curl --fail --silent --show-error --retry 12 --retry-delay 5 --retry-all-errors "https://api.$domain/health") \
        && printf '%s' "$api_health" | python3 -c 'import json,sys; t=sys.stdin.read().strip(); assert t == "ok" or json.loads(t)["status"] == "ok"' \
        && curl --fail --silent --show-error "https://studio.$domain/" >/dev/null
}
# A failed update goes back to the previous release by itself: reinstall its (still local) images and, when a migration ran,
# restore the pre-update database from the backup. The installed manifest, version and scripts are only replaced after success.
rollback() {
    echo "Update failed: $1. Rolling back to ${current_version:-the previous release}." >&2
    local migrations_after restored=no
    ! $studio_untouched || leave_out old_application_services studio
    migrations_after=$(migration_count "${new_compose[@]}")
    if [[ -n "$old_api" ]]; then
        echo 'The previous API kept running; the database stays as it is.' >&2
        drop_new_api
        leave_out old_application_services api
        ! $worker_untouched || leave_out old_application_services worker
        no_deps=(--no-deps)
    elif [[ "$migrations_after" != "$migrations_before" || -z "$migrations_after" ]]; then
        echo 'A migration may have run: restoring the database from the pre-update backup.' >&2
        "${new_compose[@]}" stop "${application_services[@]}" >&2 || true
        # pg_restore --clean would leave tables, sequences and types the new migration created, so the next update would fail
        # on them for good. Restore into an empty schema, all or nothing.
        if "${old_compose[@]}" exec -T postgres psql -U automaton -d automaton -v ON_ERROR_STOP=1 -c 'DROP SCHEMA public CASCADE; CREATE SCHEMA public;' >&2 \
            && "${old_compose[@]}" exec -T postgres pg_restore --single-transaction --exit-on-error --no-owner -U automaton -d automaton < "$backup/database.dump" >&2; then
            restored=yes
        else
            echo "Database restore failed. Recovery backup: $backup. Assess the database before retrying." >&2
        fi
    fi
    if { (( ${#changed_data_services[@]} == 0 )) || "${old_compose[@]}" up -d --no-deps --wait --wait-timeout 600 --force-recreate "${changed_data_services[@]}" >&2; } \
        && { (( ${#old_application_services[@]} == 0 )) || "${old_compose[@]}" up -d "${no_deps[@]}" --wait --wait-timeout 600 --force-recreate "${old_application_services[@]}" >&2; } \
        && "${old_compose[@]}" up -d --no-deps "${traefik_recreate[@]}" traefik >&2 && public_checks_pass; then
        echo "Rolled back: the server answers on ${current_version:-the previous release}. Database restored: $restored. Recovery backup: $backup" >&2
    else
        echo "Rollback did not restore a healthy server. Recovery backup: $backup. Assess the services before retrying." >&2
    fi
    exit 1
}
leave_out() {
    local -n list=$1
    mapfile -t list < <(printf '%s\n' "${list[@]}" | grep -vx "$2" || true)
}
why_replace_the_api() {
    local from available setting
    from=$(cat "$bundle/side-by-side-from" 2>/dev/null || true)
    available=$(awk '/^MemAvailable:/ { print int($2 / 1024) }' "${AUTOMATON_MEMINFO:-/proc/meminfo}")
    setting=$(sed -nE 's/[[:space:]]#.*//; s/^[[:space:]]*API_SIDE_BY_SIDE[[:space:]]*=//p' "$install_dir/.env" | tail -n1 | tr -d "[:space:]\"'")
    if [[ "${setting,,}" == false ]]; then echo 'API_SIDE_BY_SIDE=false is set'
    elif [[ ! "$from" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then echo 'the release does not name a version it can run next to'
    elif $allow_downgrade || [[ -z "${current_version:-}" ]]; then echo 'this is not an upgrade of a known version'
    elif dpkg --compare-versions "${current_version#server-v}" lt "$from"; then echo "the release can only run next to $from or newer"
    elif (( ${#changed_data_services[@]} )); then echo "${changed_data_services[*]} changes too"
    elif reached_through_api && [[ "$(ask_api "$api_container" GET '')" != ready ]]; then echo 'an app is reached through the API, and the installed version cannot move its tunnel'
    elif [[ "$(python3 "$bundle/configure.py" --config-dir "$config_dir" --project "$compose_project" --point-service api api)" == *skipped* ]]; then echo 'the API address is not in the Traefik files'
    elif ! can_run_twice api; then echo 'the API has a fixed container name or port'
    elif (( ${available:-0} < 600 )); then echo "only ${available:-0} MB of memory is free, 600 MB is needed"
    fi
}
reached_through_api() { grep -qs /runtime-tunnel/ "$config_dir/dynamic/managed-runtime-routes.yml"; }
ask_api() {
    timeout 40 docker exec "$1" bash -c 'exec 3<>/dev/tcp/127.0.0.1/8080 && printf "%s /internal/update/tunnels%s HTTP/1.0\r\nHost: localhost\r\nContent-Length: 0\r\n\r\n" "$1" "$2" >&3 && cat <&3' ask "$2" "$3" < /dev/null 2>/dev/null \
        | awk '{ sub(/\r$/, "") } NR == 1 { ok = $2 == 200 } body && ok { print } $0 == "" { body = 1 }' || true
}
open_tunnels_to_new_api() {
    local answer
    reached_through_api || return 0
    if python3 "$bundle/configure.py" --config-dir "$config_dir" --project "$compose_project" --next-api "$(container_name "$new_api")"; then
        sleep "$traefik_reload_seconds"
        answer=$(ask_api "$old_api" POST /open)
        echo "Apps on other machines: ${answer:-the old API did not answer}."
    fi
    return 0
}
can_run_twice() {
    python3 - "$working/new-compose.json" "$1" <<'PY'
import json, sys
service = json.load(open(sys.argv[1]))['services'][sys.argv[2]]
sys.exit(bool(service.get('container_name') or service.get('ports')))
PY
}
old_api='' new_api='' worker_untouched=false no_deps=()
wait_for_new_api() {
    local end=$((SECONDS + 600)) state restarts health
    while (( SECONDS < end )); do
        read -r state restarts health < <(docker inspect -f '{{.State.Status}} {{.RestartCount}} {{if .State.Health}}{{.State.Health.Status}}{{end}}' "$new_api")
        [[ "$health" != healthy ]] || return 0
        [[ "$state" == running || "$state" == created ]] && (( restarts == 0 )) || return 1
        sleep 2
    done
    return 1
}
roll_api() {
    point_service api "$(container_name "$old_api")" || return 1
    sleep "$traefik_reload_seconds"
    "${new_compose[@]}" up -d --no-deps --no-recreate --scale api=2 api || return 1
    new_api=$("${new_compose[@]}" ps -aq api | own_containers api | grep -vxF "$old_api") && wait_for_new_api \
        && open_tunnels_to_new_api && point_service api "$(container_name "$new_api")" || return 1
    rm -f "$config_dir/dynamic/next-api.yml"
    sleep "$traefik_reload_seconds"
    ! reached_through_api || ask_api "$old_api" POST /release
    public_checks_pass
}
drop_new_api() {
    docker start "$old_api" >/dev/null || true
    point_service api "$(container_name "$old_api")" || true
    rm -f "$config_dir/dynamic/next-api.yml"
    sleep "$traefik_reload_seconds"
    new_api=$("${new_compose[@]}" ps -aq api | own_containers api | grep -vxF "$old_api" || true)
    if [[ -n "$new_api" ]]; then
        docker logs --tail 500 "$new_api" > "$backup/new-api.log" 2>&1 || true
        docker rm -f "$new_api" >/dev/null
    fi
    point_service api api || true
}
background_api_address() {
    local key
    key=$(python3 -c 'import hashlib; key = int.from_bytes(hashlib.sha256(b"automaton:active-api").digest()[:8], "little"); print(f"classid::bigint = {key >> 32} AND objid::bigint = {key & 0xFFFFFFFF}")')
    "${new_compose[@]}" exec -T postgres psql -U automaton -d automaton -tAc "SELECT host(client_addr) FROM pg_locks JOIN pg_stat_activity USING (pid) WHERE locktype = 'advisory' AND granted AND objsubid = 1 AND $key" < /dev/null 2>/dev/null || true
}
hand_over_api() {
    local end=$((SECONDS + ${AUTOMATON_HAND_OVER_SECONDS:-900})) addresses holder
    addresses=" $(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}' "$new_api")"
    docker kill --signal USR1 "$old_api" >/dev/null || true
    while (( SECONDS < end )); do
        holder=$(background_api_address)
        [[ -z "$holder" || "$addresses" != *" $holder "* ]] || return 0
        sleep 2
    done
    echo 'Warning: the old API is still busy, for example with a backup; it is stopped now, as in every earlier update.' >&2
}
roll_studio() {
    local old old_name new new_name address
    old=$("${new_compose[@]}" ps -q studio) && old_name=$(container_name "$old") && point_service studio "$old_name" || return 1
    sleep "$traefik_reload_seconds"
    if "${new_compose[@]}" up -d --no-deps --no-recreate --scale studio=2 --wait --wait-timeout 120 studio \
        && new=$("${new_compose[@]}" ps -q studio | grep -vxF "$old") && new_name=$(container_name "$new") \
        && address=$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}' "$new" | cut -d' ' -f1) \
        && curl --fail --silent --show-error --retry 10 --retry-delay 1 --retry-all-errors "http://$address/" >/dev/null \
        && point_service studio "$new_name"; then
        sleep "$traefik_reload_seconds"
        { docker stop "$old" && docker rm "$old"; } >/dev/null && point_service studio studio \
            || echo 'Warning: the old Studio container could not be removed; the next update removes it.' >&2
        return 0
    fi
    point_service studio "$old_name" || true
    sleep "$traefik_reload_seconds"
    new=$("${new_compose[@]}" ps -aq studio | grep -vxF "$old" || true)
    [[ -z "$new" ]] || docker rm -f "$new" >/dev/null
    point_service studio studio || true
    return 1
}
if can_run_twice studio; then
    studio_untouched=true
    leave_out application_services studio
fi
changed_data_services=()
for service in "${changed_infrastructure[@]}"; do
    [[ "$service" == traefik ]] || changed_data_services+=("$service")
done
if (( ${#changed_data_services[@]} )); then
    echo "Updating ${changed_data_services[*]}."
    "${new_compose[@]}" up -d --no-deps --wait --wait-timeout 600 "${changed_data_services[@]}" || rollback 'infrastructure services did not become healthy'
fi
no_api_reason=$(why_replace_the_api)
if [[ -z "$no_api_reason" ]]; then
    echo 'Starting the new API next to the running one.'
    leave_out application_services api
    leave_out application_services worker
    no_deps=(--no-deps)
    worker_untouched=true
    old_api=$api_container
    roll_api || rollback 'the new API did not become healthy'
else
    echo "Replacing the API; it is away for a moment ($no_api_reason)."
fi
if (( ${#application_services[@]} )) && ! "${new_compose[@]}" up -d "${no_deps[@]}" --wait --wait-timeout 600 "${recreate[@]}" "${application_services[@]}"; then
    rollback 'services did not become healthy'
fi
if $studio_untouched; then
    echo 'Updating Studio next to the running one.'
    roll_studio || rollback 'the new Studio did not become healthy'
    studio_untouched=false
    application_services+=(studio)
fi
echo 'Checking that the new release answers.'
# Recreate, not restart, so a newly added mount such as the certs folder (#1814) takes effect; an unchanged Traefik is left alone.
echo 'Updating Traefik.'
"${new_compose[@]}" up -d --no-deps --wait --wait-timeout 120 "${traefik_recreate[@]}" traefik || rollback 'Traefik did not start'
if ! public_checks_pass; then
    rollback 'public route validation failed'
fi
if [[ -n "$old_api" ]]; then
    echo 'Moving the background work to the new API.'
    hand_over_api
    worker_untouched=false
    "${new_compose[@]}" up -d --no-deps --wait --wait-timeout 600 "${recreate[@]}" worker || rollback 'the Worker did not become healthy'
    { docker stop -t 60 "$old_api" && docker rm "$old_api"; } >/dev/null && point_service api api \
        || echo 'Warning: the old API container could not be removed; the next update removes it.' >&2
    old_api=''
    application_services+=(api worker)
fi
echo 'Keeping requests between apps out of the access log.'
traefik_version=$("${new_compose[@]}" exec -T traefik traefik version < /dev/null 2>/dev/null | awk '$1 == "Version:" { print $2; exit }' || true)
if ! connections_output=$(python3 "$bundle/configure.py" --config-dir "$config_dir" --ensure-connections-route "$traefik_version"); then
    echo 'Warning: requests between apps could not be kept out of the access log. The rest of the update is complete.' >&2
elif [[ "$connections_output" == *'RESULT=skipped'* ]]; then
    echo "Warning: requests between apps appear in the access log, because Traefik ${traefik_version:-of an unknown version} is older than 3.4.1." >&2
fi
# store.<domain> now goes through the API (#1931): point its route there, then remove the retired store container.
echo 'Pointing store.'"$domain"' at Front Keeper or its install hint.'
if python3 "$bundle/configure.py" --config-dir "$config_dir" --ensure-store; then
    [[ -z "$old_store_container" ]] || docker rm -f "$old_store_container" >/dev/null 2>&1 || true
else
    printf 'Warning: the store.%s route could not be updated; the retired store container was left running. The rest of the update is complete.\n' "$domain" >&2
fi
install -m 0600 "$bundle/release.env" "$install_dir/release.env"
install -m 0644 "$bundle/compose.yaml" "$install_dir/compose.yaml"
[[ ! -f "$bundle/infrastructure-lines.env" ]] || install -m 0644 "$bundle/infrastructure-lines.env" "$install_dir/infrastructure-lines.env"
install -m 0644 "$bundle/version" "$install_dir/version"
install -m 0700 "$bundle/update.sh" "$install_dir/update.sh"
install -m 0700 "$bundle/install.sh" "$install_dir/install.sh"
for tool in configure.py explain_certificate_failure.py check_dns.py fail2ban.sh watchdog.py host_security.py; do
    [[ ! -f "$bundle/$tool" ]] || install -m 0700 "$bundle/$tool" "$install_dir/$tool"
done
# The responder container runs as an unprivileged user and bind-mounts this script, so it must be world-readable.
[[ ! -f "$bundle/acme_responder.py" ]] || install -m 0644 "$bundle/acme_responder.py" "$install_dir/acme_responder.py"
if [[ -d "$bundle/fail2ban" ]]; then
    { rm -rf -- "$install_dir/fail2ban" && cp -r "$bundle/fail2ban" "$install_dir/fail2ban" && chmod -R go-w "$install_dir/fail2ban"; } \
        || echo 'Warning: the fail2ban files could not be copied.' >&2
fi
echo "Updated to $version. Recovery backup: $backup"
ensure_backups
ensure_website_deploy
# Scanners and password guessers are banned at the firewall by default; the update is complete without it.
if [[ -f "$install_dir/fail2ban.sh" && -d "$install_dir/fail2ban" ]]; then
    bash "$install_dir/fail2ban.sh" --install-dir "$install_dir" \
        || echo "Warning: fail2ban could not be set up. Run: sudo bash $install_dir/fail2ban.sh" >&2
fi
# Alerts when the containers, the data or the backup are missing; the update is complete without it.
if [[ -f "$install_dir/watchdog.py" ]]; then
    python3 "$install_dir/watchdog.py" --install-units --install-dir "$install_dir" \
        || echo "Warning: the watchdog could not be enabled. Run: sudo python3 $install_dir/watchdog.py --install-units" >&2
fi
# Housekeeping runs only after success; a failure here never affects the completed update.
# Only directories this updater created (server-v<version>-<UTC time>-<random>) are rotated.
mapfile -t old_backups < <(find "$backup_root" -mindepth 1 -maxdepth 1 -type d -regextype posix-extended \
    -regex '.*/server-v[0-9][^/]*-[0-9]{8}T[0-9]{6}Z-[A-Za-z0-9]{6}' -printf '%T@ %p\n' | sort -rn | cut -d' ' -f2- | tail -n +"$((keep_backups + 1))")
for old_backup in "${old_backups[@]}"; do
    [[ "$old_backup" != "$backup" ]] || continue
    rm -rf -- "$old_backup" && echo "Removed old update backup: $old_backup" || echo "Warning: could not remove $old_backup" >&2
done
# Remove the previous release's application images unless a container still uses them.
python3 - "$backup/release.env" "$bundle/release.env" <<'PY' | while IFS= read -r image; do
import sys
def read(path):
    return dict(line.strip().split('=', 1) for line in open(path) if line.strip())
old, new = read(sys.argv[1]), read(sys.argv[2])
current = set(new.values())
for name in ('API_IMAGE', 'WORKER_IMAGE', 'STUDIO_IMAGE', 'STORE_IMAGE', 'AGE_IMAGE'):
    if old.get(name) and old[name] not in current:
        print(old[name])
PY
    if docker image inspect "$image" >/dev/null 2>&1; then
        docker image rm "$image" >/dev/null 2>&1 && echo "Removed previous image: $image" || echo "Kept previous image still in use: $image"
    fi
done
free_kb=$(df -Pk "$backup_root" | awk 'NR==2 {print $4}')
printf 'Free disk space: %s GiB.\n' "$((free_kb / 1048576))"
(( free_kb >= 10485760 )) || echo 'Warning: less than 10 GiB is free; the next update will refuse to start until space is freed.' >&2
echo 'Copy the backup to encrypted off-host storage; keep the database and Data Protection keys together.'
