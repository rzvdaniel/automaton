#!/usr/bin/env bash
# Restore an Automaton server from a backup made by backup.sh.
#
#   restore.sh automaton-YYYYMMDDTHHMMSSZ
#   restore.sh automaton-YYYYMMDDTHHMMSSZ --app <app id or Compose project>
#   restore.sh --apply-app-request   restore the one app requested from an app (automaton-backup-restore.path)
#
# Replaces the whole database, the API/Worker Data Protection keys and the app data with the backup.
# Everything written after that backup is lost. A safety backup of the current state is
# taken first. API, Worker, Studio and the app store are stopped during the restore.
# With --app only that one app's data is restored (the database and the other apps are untouched).
set -euo pipefail
umask 077

install_dir=/opt/automaton-server
name=''
archive=''
key=''
confirm=''
app=''
from_request=''
while (($#)); do
    case "$1" in
        --install-dir) install_dir="${2:?Missing installation directory}"; shift 2 ;;
        --confirm) confirm="${2:?Missing domain}"; shift 2 ;;
        --archive) archive="${2:?Missing archive file}"; shift 2 ;;
        --app) app="${2:?Missing app id or Compose project}"; shift 2 ;;
        --apply-app-request) from_request=1; shift ;;
        --key) key="${2:?Missing age identity file}"; shift 2 ;;
        --help) sed -n '2,11p' "$0"; exit 0 ;;
        -*) echo "Unknown option: $1" >&2; exit 2 ;;
        *) name="$1"; shift ;;
    esac
done
[[ $EUID -eq 0 ]] || { echo 'Run as root (sudo).' >&2; exit 1; }
# The request is consumed before the lock so a busy lock cannot leave it to be retried forever.
# Held for the whole restore so the watchdog does not start the stopped containers on a half-restored database.
request=''
if [[ -n "$from_request" ]]; then
    request_file="${AUTOMATON_BACKUP_REQUEST_DIR:-/var/lib/automaton/backup/requests}/restore-app.json"
    request=$(cat -- "$request_file" 2>/dev/null) || true
    rm -f -- "$request_file"
fi
exec 8>"${AUTOMATON_LOCK_FILE:-/run/lock/automaton-install.lock}"
flock -n 8 || { echo 'Another installation, update or restore is running.' >&2; exit 1; }
status_file=''
if [[ -n "$from_request" ]]; then
    config_dir=$(grep -m1 '^CONFIG_DIR=' "$install_dir/.env" | cut -d= -f2-)
    status_file="${config_dir:-/etc/automaton}/status/restore-app.json"
    # The API only drops this file after checking the viewer; it is checked again here because this unit runs as root.
    values=$(python3 -c 'import json,sys; d=json.loads(sys.argv[1]); print(d["backup"], d["app"])' "$request" 2>/dev/null) || values=''
    read -r name app <<< "$values"
    [[ "$name" =~ ^automaton-[0-9]{8}T[0-9]{6}Z$ && "$app" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]] || { echo 'Ignored an invalid app restore request.' >&2; exit 1; }
    write_restore_status() {
        python3 - "$status_file" "$1" "$name" "$app" "$2" "$started" <<'PY'
import json, os, sys, tempfile
from datetime import datetime, timezone
target, state, backup, app, error, started = sys.argv[1:]
now = datetime.now(timezone.utc).isoformat(timespec='seconds').replace('+00:00', 'Z')
status = {'state': state, 'backup': backup, 'app': app, 'startedAt': started,
          'finishedAt': None if state == 'running' else now, 'error': error or None}
os.makedirs(os.path.dirname(target), mode=0o755, exist_ok=True)
fd, temporary = tempfile.mkstemp(dir=os.path.dirname(target))
with os.fdopen(fd, 'w') as stream:
    json.dump(status, stream)
os.chmod(temporary, 0o644)
os.replace(temporary, target)
PY
    }
    started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
    write_restore_status running ''
    trap 'code=$?; if ((code == 0)); then write_restore_status done ""; else write_restore_status failed "The restore failed. On the server run: sudo journalctl -u automaton-backup-restore.service"; fi' EXIT
fi
[[ -z "$archive" || -z "$name" || -n "$from_request" ]] || { echo 'Choose either a backup name or --archive, not both.' >&2; exit 2; }
backup_root="$install_dir/backups/nightly"
install -d -m 0700 "$install_dir/backups"
if [[ -n "$archive" || -n "$key" ]]; then
    [[ -n "$archive" && -n "$key" ]] || { echo 'Specify both --archive and --key.' >&2; exit 2; }
    [[ -f "$archive" && -f "$key" ]] || { echo 'Archive or key file not found.' >&2; exit 1; }
    working=$(mktemp -d "$install_dir/backups/.restore.XXXXXX")
    trap 'rm -rf -- "$working"' EXIT
    age_image=$(grep -m1 '^AGE_IMAGE=' "$install_dir/release.env" | cut -d= -f2-)
    [[ "$age_image" =~ @sha256:[0-9a-f]{64}$ ]] || { echo 'The release manifest has no pinned age image.' >&2; exit 1; }
    docker run --rm -i -v "$key:/identity:ro" "$age_image" age --decrypt -i /identity < "$archive" > "$working/backup.tar"
    python3 - "$working/backup.tar" "$working" <<'PY'
import pathlib, re, sys, tarfile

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
archive, destination = sys.argv[1:]
with tarfile.open(archive, 'r:') as source:
    members = source.getmembers()
    roots = set()
    for member in members:
        path = pathlib.PurePosixPath(member.name)
        if path.is_absolute() or '..' in path.parts or not path.parts:
            raise SystemExit('Archive contains an unsafe path.')
        if not re.fullmatch(r'automaton-[0-9]{8}T[0-9]{6}Z', path.parts[0]):
            raise SystemExit('Archive contains an invalid backup path.')
        roots.add(path.parts[0])
        if not (member.isdir() or member.isfile()) or getattr(member, 'sparse', None):
            raise SystemExit('Archive contains an unsupported file type.')
    if len(roots) != 1:
        raise SystemExit('Archive must contain exactly one backup directory.')
    extract(source, destination, members)
PY
    rm "$working/backup.tar"
    mapfile -t restored < <(find "$working" -mindepth 1 -maxdepth 1 -type d -name 'automaton-*' -printf '%f\n')
    [[ ${#restored[@]} == 1 ]] || { echo 'Archive must contain exactly one backup directory.' >&2; exit 1; }
    name=${restored[0]}
    [[ "$name" =~ ^automaton-[0-9]{8}T[0-9]{6}Z$ ]] || { echo 'Archive contains an invalid backup name.' >&2; exit 1; }
    backup="$working/$name"
else
if [[ -z "$name" ]]; then
    echo 'Choose a backup to restore:' >&2
    bash "$install_dir/backup.sh" --install-dir "$install_dir" --list >&2
    echo "Then run: sudo bash $install_dir/restore.sh <backup name>" >&2
    exit 2
fi
[[ "$name" =~ ^automaton-[0-9]{8}T[0-9]{6}Z$ ]] || { echo "Not a backup name: $name" >&2; exit 2; }
backup="$backup_root/$name"
[[ -d "$backup" ]] || { echo "Backup not found: $backup" >&2; exit 1; }
fi
[[ -f "$backup/database.dump" ]] || { echo 'This is not a PostgreSQL backup (no database.dump); nothing was restored.' >&2; exit 1; }
(cd "$backup" && sha256sum -c --quiet SHA256SUMS) || { echo 'The backup failed its checksum verification; it was not restored.' >&2; exit 1; }

# app-data:begin
# restore_app_data <only this app id/project, or empty for all> <helper image> <backup directory>
restore_app_data() {
    local only="$1" helper="$2" backup="$3" manifest="$3/app-data/manifest.tsv" kind key volume sub file label found=0 ids here
    [[ -f "$manifest" ]] || { echo 'This backup has no app data (it was taken before app data was included).'; return 0; }
    while IFS=$'\t' read -r kind key volume sub file; do
        [[ -z "$only" || "$key" == "$only" ]] || continue
        # The manifest comes from a backup that may have been carried in from elsewhere: accept only the shapes backup.sh writes.
        [[ "$kind" =~ ^(web|compose)$ && "$volume" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ && "$key" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ \
            && "$file" =~ ^[0-9]+\.tar\.gz$ && "$sub" =~ ^(\.|workspace/data/[0-9a-f-]{36}|[a-zA-Z0-9][a-zA-Z0-9_.-]*)$ ]] \
            || { echo 'The backup has an invalid app data entry; nothing was restored for it.' >&2; return 1; }
        found=1
        if ! docker volume inspect "$volume" >/dev/null 2>&1; then
            if [[ "$kind" == compose ]]; then
                docker volume create --label "com.docker.compose.project=$key" --label "com.docker.compose.volume=$sub" "$volume" >/dev/null
                sub=.
            else
                # A fresh server's Runner has its own workspace volume (the name carries the installation id): use it when it is the only one.
                mapfile -t here < <(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume)
                if ((${#here[@]} == 1)); then
                    echo "Volume $volume does not exist on this host; restoring app $key into the Runner volume ${here[0]}."
                    volume="${here[0]}"
                else
                    echo "Skipping app $key: volume $volume does not exist on this host and it has ${#here[@]} Runner workspace volumes (install the Runner first)." >&2
                    continue
                fi
            fi
        fi
        if [[ "$kind" == web ]]; then label="com.automaton.app-id=$key"; else label="com.docker.compose.project=$key"; fi
        mapfile -t ids < <(docker ps -q --filter "label=$label")
        if ((${#ids[@]})); then docker stop "${ids[@]}" >/dev/null; fi
        echo "Restoring data of $kind app $key ($volume)..."
        gzip -dc "$backup/app-data/$file" | docker run --rm -i --user 0:0 --entrypoint sh -v "$volume:/v" "$helper" \
            -ec 'd="/v/$1"; mkdir -p "$d"; find "$d" -mindepth 1 -delete; tar -xpf - -C "$d"' _ "$sub"
        if ((${#ids[@]})); then docker start "${ids[@]}" >/dev/null; fi
    done < "$manifest"
    if [[ -n "$only" ]] && ((found == 0)); then
        echo "This backup has no data for $only. It has:" >&2
        cut -f2 "$manifest" | sort -u >&2
        return 1
    fi
}
# app-data:end

config_dir=$(grep -m1 '^CONFIG_DIR=' "$install_dir/.env" | cut -d= -f2-)
domain=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["domain"])' "${config_dir:-/etc/automaton}/installation.json")
compose=(docker compose --project-directory "$install_dir" --env-file "$install_dir/release.env" --env-file "$install_dir/.env" -f "$install_dir/compose.yaml")
[[ -f "$install_dir/compose.override.yaml" ]] && compose+=(-f "$install_dir/compose.override.yaml")

backup_version=$(cat "$backup/version" 2>/dev/null || echo unknown)
current_version=$(cat "$install_dir/version" 2>/dev/null || echo unknown)
echo "Restoring $name (server $backup_version) on $domain (server $current_version)."
if [[ -n "$app" ]]; then
    echo "This replaces the data of $app only. Everything that app wrote after the backup is lost."
else
    echo 'This replaces the database, Data Protection keys and app data. Everything written after the backup is lost.'
fi
if [[ "$backup_version" != "$current_version" ]]; then
    echo "Warning: the backup was taken on $backup_version. The API applies newer database migrations on start; restoring onto an older server version is not supported." >&2
fi
[[ -z "$from_request" ]] || confirm=$domain
if [[ -z "$confirm" ]]; then
    [[ -t 0 ]] || { echo "Confirm non-interactively with --confirm $domain" >&2; exit 2; }
    read -r -p "Type the server domain ($domain) to continue: " confirm
fi
[[ "$confirm" == "$domain" ]] || { echo 'Confirmation did not match; nothing was changed.' >&2; exit 1; }

if [[ -n "$app" ]]; then
    [[ -f "$backup/app-data/manifest.tsv" ]] && cut -f2 "$backup/app-data/manifest.tsv" | grep -Fxq -- "$app" \
        || { echo "This backup has no data for $app. Nothing was changed." >&2; exit 1; }
fi
echo 'Taking a safety backup of the current state...'
bash "$install_dir/backup.sh" --install-dir "$install_dir" --safety

server_container() {
    local project fixed
    read -r project fixed < <("${compose[@]}" --profile '*' config --format json | python3 -c 'import json, sys; config = json.load(sys.stdin); print(config.get("name", "automaton-server"), config["services"].get(sys.argv[1], {}).get("container_name", ""))' "$1")
    docker ps -a --no-trunc --filter "label=com.docker.compose.service=$1" --format '{{.ID}} {{.Names}}' \
        | awk -v fixed="$fixed" -v pattern="^$project-$1-[0-9]+$" '(fixed != "" ? $2 == fixed : $2 ~ pattern) && !found++ { print $1 }'
}
api=$(server_container api)
worker=$(server_container worker)
[[ -n "$api" && -n "$worker" ]] || { echo 'The API or Worker container is missing. Nothing was restored.' >&2; exit 1; }

if [[ -n "$app" ]]; then
    restore_app_data "$app" "$(docker inspect --format '{{.Config.Image}}' "$api")" "$backup"
    echo "Restored the data of $app from $name. The pre-restore state is kept as the newest backup in $backup_root."
    exit 0
fi

applications=(api worker studio store)
existing=$("${compose[@]}" config --services)
services=()
for service in "${applications[@]}"; do grep -Fxq "$service" <<<"$existing" && services+=("$service"); done
echo "Stopping ${services[*]}..."
"${compose[@]}" stop "${services[@]}"

echo 'Restoring the database...'
# Recreate the database, so tables added after the backup do not survive and the restored schema
# matches the backup exactly. The dump recreates the citext extension and the application schemas.
"${compose[@]}" exec -T postgres psql -U automaton -d postgres -v ON_ERROR_STOP=1 \
    -c 'DROP DATABASE IF EXISTS automaton WITH (FORCE)' -c 'CREATE DATABASE automaton' < /dev/null
"${compose[@]}" exec -T postgres pg_restore -U automaton -d automaton --exit-on-error --no-owner < "$backup/database.dump"
# Studio Home lists the connections between apps that came back, because removed ones can return.
python3 - "${config_dir:-/etc/automaton}/status/restored.json" "$name" <<'PY' || echo 'Warning: the restore could not be recorded, so Home will not list the restored connections between apps. Check them on the apps.' >&2
import json, os, sys, tempfile
from datetime import datetime, timezone
target, backup = sys.argv[1:]
os.makedirs(os.path.dirname(target), mode=0o755, exist_ok=True)
fd, temporary = tempfile.mkstemp(dir=os.path.dirname(target))
with os.fdopen(fd, 'w') as stream:
    json.dump({'backup': backup, 'restoredAt': datetime.now(timezone.utc).isoformat(timespec='seconds').replace('+00:00', 'Z')}, stream)
os.chmod(temporary, 0o644)
os.replace(temporary, target)
PY

echo 'Restoring Data Protection keys...'
restore_keys() {
    local container="$1" archive="$2" helper
    helper=$(docker inspect --format '{{.Config.Image}}' "$container")
    local volume
    volume=$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/app/data-protection-keys"}}{{.Name}}{{end}}{{end}}' "$container")
    [[ -n "$volume" ]] || { echo "No Data Protection key volume on $container." >&2; return 1; }
    gzip -dc "$archive" | docker run --rm -i --user 0:0 --entrypoint sh -v "$volume:/keys" "$helper" \
        -ec 'o=$(stat -c %u:%g /keys); find /keys -mindepth 1 -delete; tar -xf - -C /keys; chown -R "$o" /keys'
}
restore_keys "$api" "$backup/api-keys.tar.gz"
restore_keys "$worker" "$backup/worker-keys.tar.gz"

restore_app_data '' "$(docker inspect --format '{{.Config.Image}}' "$api")" "$backup"

echo "Starting ${services[*]}..."
"${compose[@]}" up -d --wait --wait-timeout 600 "${services[@]}"
curl --fail --silent --show-error --retry 12 --retry-delay 5 --retry-all-errors "https://studio.$domain/api/install/status" >/dev/null
echo "Restored $name. The pre-restore state is kept as the newest backup in $backup_root."
