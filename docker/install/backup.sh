#!/usr/bin/env bash
# Back up an Automaton server: a consistent database dump, the API and Worker Data Protection
# keys that decrypt it, and the data of every app this host runs (web app data directories and
# Compose volumes). Runs nightly from automaton-backup.timer.
#
#   backup.sh                  take a backup now and rotate old ones
#   backup.sh --install-timer  install and start the nightly systemd timer, and the unit that starts a backup
#                              requested from Studio or the CLI (automaton-backup-request.path)
#   backup.sh --list           list backups
#   backup.sh --apply-settings apply a requested change of the number of backups kept and the nightly time
set -euo pipefail
umask 077

install_dir=/opt/automaton-server
keep=''
safety=''
mode=backup
while (($#)); do
    case "$1" in
        --install-dir) install_dir="${2:?Missing installation directory}"; shift 2 ;;
        --keep) keep="${2:?Missing number of backups to keep}"; shift 2 ;;
        --safety) safety=1; shift ;;
        --install-timer) mode=timer; shift ;;
        --list) mode=list; shift ;;
        --apply-settings) mode=settings; shift ;;
        --help) sed -n '2,11p' "$0"; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done
[[ -z "$keep" || "$keep" =~ ^[1-9][0-9]*$ ]] || { echo '--keep must be a positive number.' >&2; exit 2; }
[[ $EUID -eq 0 ]] || { echo 'Run as root (sudo).' >&2; exit 1; }
[[ -f "$install_dir/release.env" && -f "$install_dir/.env" ]] || { echo "No Automaton installation found in $install_dir." >&2; exit 1; }

backup_root="$install_dir/backups/nightly"
config_dir=$(grep -m1 '^CONFIG_DIR=' "$install_dir/.env" | cut -d= -f2-)
config_dir=${config_dir:-/etc/automaton}
if grep -q '^AGE_IMAGE=' "$install_dir/release.env"; then
    age_image=$(grep -m1 '^AGE_IMAGE=' "$install_dir/release.env" | cut -d= -f2-)
    [[ -n "$age_image" ]] || { echo 'The release manifest has an empty age image.' >&2; exit 1; }
else
    age_image=''
fi
recipient_file="$config_dir/backup-recipient"
identity_file="$config_dir/secrets/backup-key"
status_dir="$config_dir/status"
request_dir=${AUTOMATON_BACKUP_REQUEST_DIR:-/var/lib/automaton/backup/requests}
key_handover_dir=${AUTOMATON_BACKUP_KEY_HANDOVER_DIR:-/var/lib/automaton/backup/key-handover}
settings_file="$config_dir/backup-settings"
settings_request="$request_dir/settings.json"
name_pattern='^automaton-[0-9]{8}T[0-9]{6}Z$'

# settings:begin
# The number of backups kept and the nightly time (UTC) live in one file that updates never rewrite.
default_keep=7
default_time=03:00
min_keep=3
max_safety_backups=3
valid_time() { [[ "$1" =~ ^([01][0-9]|2[0-3]):[0-5][0-9]$ ]]; }
valid_keep() { [[ "$1" =~ ^[0-9]{1,3}$ ]] && ((10#$1 >= min_keep)); }
# load_settings <settings file>: sets configured_keep (the saved number, shown in the status), keep (unless --keep was given) and nightly_time; a bad value falls back to the default.
load_settings() {
    local file="$1" saved_keep='' saved_time=''
    if [[ -f "$file" && ! -L "$file" ]]; then
        saved_keep=$(sed -n 's/^keep=//p' "$file" | head -1)
        saved_time=$(sed -n 's/^time=//p' "$file" | head -1)
    fi
    valid_keep "$saved_keep" || saved_keep=$default_keep
    valid_time "$saved_time" || saved_time=$default_time
    configured_keep=$((10#$saved_keep))
    keep=${keep:-$configured_keep}
    nightly_time=$saved_time
}
save_settings() {
    local file="$1" temporary
    temporary=$(mktemp "$file.XXXXXX")
    printf 'keep=%s\ntime=%s\n' "$2" "$3" > "$temporary"
    chmod 0644 "$temporary"
    mv -- "$temporary" "$file"
}
# settings:end

load_settings "$settings_file"

compose=(docker compose --project-directory "$install_dir" --env-file "$install_dir/release.env" --env-file "$install_dir/.env" -f "$install_dir/compose.yaml")
if [[ -f "$install_dir/compose.override.yaml" ]]; then
    compose+=(-f "$install_dir/compose.override.yaml")
fi

list_backups() {
    [[ -d "$backup_root" ]] || return 0
    find "$backup_root" -mindepth 1 -maxdepth 1 -type d -regextype posix-extended -regex ".*/automaton-[0-9]{8}T[0-9]{6}Z" \
        -printf '%f\n' 2>/dev/null | sort -r
}

# Studio reads this file (public metadata only: names, times, sizes, last error).
write_status() {
    remove_confirmed_key
    local ok="$1" error="$2"
    install -d -m 0755 "$status_dir"
    # When the timer fires next (empty if it is not installed); systemd prints it in the server's time zone.
    local next_run
    local next_raw
    next_raw=$(systemctl show automaton-backup.timer -p NextElapseUSecRealtime --value 2>/dev/null || true)
    next_run=''
    if [[ -n "$next_raw" && "$next_raw" != n/a ]]; then
        next_run=$(date -u -d "$next_raw" +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || true)
    fi
    python3 - "$backup_root" "$status_dir/backup.json" "$ok" "$error" "$configured_keep" "$recipient_file" "$next_run" "$nightly_time" "$key_handover_dir" <<'PY'
import json, os, shlex, sys, tempfile
from datetime import datetime, timezone
root, target, ok, error, keep, recipient_file, next_run, nightly_time, handover_dir = sys.argv[1:]
identity_file = os.path.join(os.path.dirname(recipient_file), 'secrets', 'backup-key')
previous = {}
try:
    previous = json.load(open(target))
except (OSError, ValueError):
    pass
backups = []
if os.path.isdir(root):
    for name in sorted(os.listdir(root), reverse=True):
        path = os.path.join(root, name)
        if not (name.startswith('automaton-') and os.path.isdir(path) and os.path.isfile(os.path.join(path, 'SHA256SUMS'))):
            continue
        size = sum(os.path.getsize(os.path.join(d, f)) for d, _, files in os.walk(path) for f in files)
        created = datetime.strptime(name[len('automaton-'):], '%Y%m%dT%H%M%SZ').replace(tzinfo=timezone.utc)
        archive = os.path.join(root, name + '.tar.age')
        archive_size = None
        archive_hash = None
        archive_mtime_ns = None
        if os.path.isfile(archive):
            stat = os.stat(archive)
            archive_size = stat.st_size
            archive_mtime_ns = stat.st_mtime_ns
            cached = next((item for item in previous.get('backups', []) if item.get('name') == name), {})
            if cached.get('archiveSizeBytes') == archive_size and cached.get('archiveMtimeNs') == archive_mtime_ns:
                archive_hash = cached.get('archiveSha256')
            else:
                import hashlib
                digest = hashlib.sha256()
                with open(archive, 'rb') as source:
                    for block in iter(lambda: source.read(1024 * 1024), b''):
                        digest.update(block)
                archive_hash = digest.hexdigest()
        apps = {}
        try:
            for line in open(os.path.join(path, 'app-data', 'manifest.tsv')):
                fields = line.rstrip('\n').split('\t')
                if len(fields) == 5:
                    entry = apps.setdefault(fields[1], {'id': fields[1], 'kind': fields[0], 'sizeBytes': 0})
                    entry['sizeBytes'] += os.path.getsize(os.path.join(path, 'app-data', fields[4]))
        except OSError:
            pass
        try:
            warnings = [line.strip() for line in open(os.path.join(path, 'warnings.txt')) if line.strip()]
        except OSError:
            warnings = []
        remote_apps = []
        try:
            for line in open(os.path.join(path, 'remote-apps.tsv')):
                fields = line.rstrip('\n').split('\t')
                if len(fields) == 3:
                    remote_apps.append({'id': fields[0], 'name': fields[1], 'runner': fields[2]})
        except OSError:
            pass
        backups.append({'name': name, 'remoteApps': remote_apps, 'warnings': warnings, 'createdAt': created.isoformat().replace('+00:00', 'Z'), 'sizeBytes': size, 'apps': sorted(apps.values(), key=lambda a: a['id']),
                        'archiveSizeBytes': archive_size, 'archiveSha256': archive_hash, 'archiveMtimeNs': archive_mtime_ns})
now = datetime.now(timezone.utc).isoformat(timespec='seconds').replace('+00:00', 'Z')
status = {
    'lastAttemptAt': previous.get('lastAttemptAt') if ok == 'settings' else now,
    'lastSuccessAt': now if ok == 'true' else previous.get('lastSuccessAt'),
    'lastError': previous.get('lastError') if ok == 'settings' else (None if ok == 'true' else error),
    'nextRunAt': next_run or None,
    'keep': int(keep),
    'nightlyTime': nightly_time,
    'directory': root,
    'backupRecipient': open(recipient_file).read().strip() if os.path.isfile(recipient_file) else None,
    'backupKeyCommand': 'sudo cat ' + shlex.quote(identity_file) if os.path.isfile(identity_file) else None,
    'backupKeyRemoveCommand': 'sudo rm -f ' + shlex.quote(identity_file) + ' ' + shlex.quote(os.path.join(handover_dir, 'backup-key')) if os.path.isfile(identity_file) else None,
    'restoreCheck': previous.get('restoreCheck'),
    'warnings': backups[0]['warnings'] if backups else [],
    'remoteApps': backups[0]['remoteApps'] if backups else [],
    'backups': backups,
}
fd, temporary = tempfile.mkstemp(dir=os.path.dirname(target))
with os.fdopen(fd, 'w') as stream:
    json.dump(status, stream, indent=2)
os.chmod(temporary, 0o644)
os.replace(temporary, target)
PY
}

# The API only drops settings.json; this root unit validates it again before anything is saved.
apply_settings() {
    local request values new_keep new_time
    request=$(cat -- "$settings_request" 2>/dev/null) || true
    rm -f -- "$settings_request"
    values=$(python3 -c 'import json,sys; d=json.loads(sys.argv[1]); print(d["keep"], d["time"])' "$request" 2>/dev/null) \
        || { echo 'Ignored an unreadable backup settings request.' >&2; return 1; }
    read -r new_keep new_time <<< "$values"
    valid_keep "$new_keep" && valid_time "$new_time" || { echo 'Ignored an invalid backup settings request.' >&2; return 1; }
    save_settings "$settings_file" "$((10#$new_keep))" "$new_time"
    keep=$((10#$new_keep))
    configured_keep=$keep
    nightly_time=$new_time
    install_timer
    write_status settings '' || true
}

install_timer() {
    cat > /etc/systemd/system/automaton-backup.service <<UNIT
[Unit]
Description=Automaton nightly database and key backup
After=docker.service
Requires=docker.service

[Service]
Type=oneshot
ExecStart=/usr/bin/env bash $install_dir/backup.sh --install-dir $install_dir
UNIT
    cat > /etc/systemd/system/automaton-backup.timer <<UNIT
[Unit]
Description=Run the Automaton backup nightly

[Timer]
OnCalendar=*-*-* $nightly_time:00
RandomizedDelaySec=1h
Persistent=true

[Install]
WantedBy=timers.target
UNIT
    # The API container never gets root: it only drops request.json here, and this path unit starts the same service.
    install -d -m 0755 "$(dirname "$request_dir")"
    install -d -m 0700 "$request_dir" "$key_handover_dir"
    cat > /etc/systemd/system/automaton-backup-request.service <<UNIT
[Unit]
Description=Start an Automaton backup requested from Studio or the CLI
After=docker.service
Wants=docker.service
StartLimitIntervalSec=0

[Service]
Type=oneshot
ExecStartPre=/bin/rm -rf -- $request_dir/request.json
ExecStart=/usr/bin/systemctl start automaton-backup.service
UNIT
    cat > /etc/systemd/system/automaton-backup-request.path <<UNIT
[Unit]
Description=Watch for Automaton backup requests

[Path]
PathExists=$request_dir/request.json
Unit=automaton-backup-request.service
TriggerLimitIntervalSec=0

[Install]
WantedBy=multi-user.target
UNIT
    cat > /etc/systemd/system/automaton-backup-settings.service <<UNIT
[Unit]
Description=Apply backup settings requested from an app

[Service]
Type=oneshot
ExecStart=/usr/bin/env bash $install_dir/backup.sh --install-dir $install_dir --apply-settings
UNIT
    cat > /etc/systemd/system/automaton-backup-settings.path <<UNIT
[Unit]
Description=Watch for Automaton backup settings requests

[Path]
PathExists=$settings_request
Unit=automaton-backup-settings.service
TriggerLimitIntervalSec=0

[Install]
WantedBy=multi-user.target
UNIT
    cat > /etc/systemd/system/automaton-backup-restore.service <<UNIT
[Unit]
Description=Restore one app from a backup requested from an app
After=docker.service
Requires=docker.service

[Service]
Type=oneshot
ExecStart=/usr/bin/env bash $install_dir/restore.sh --install-dir $install_dir --apply-app-request
UNIT
    cat > /etc/systemd/system/automaton-backup-restore.path <<UNIT
[Unit]
Description=Watch for Automaton app restore requests

[Path]
PathExists=$request_dir/restore-app.json
Unit=automaton-backup-restore.service
TriggerLimitIntervalSec=0

[Install]
WantedBy=multi-user.target
UNIT
    chmod 0644 /etc/systemd/system/automaton-backup-restore.service /etc/systemd/system/automaton-backup-restore.path \
        /etc/systemd/system/automaton-backup.service /etc/systemd/system/automaton-backup.timer \
        /etc/systemd/system/automaton-backup-request.service /etc/systemd/system/automaton-backup-request.path \
        /etc/systemd/system/automaton-backup-settings.service /etc/systemd/system/automaton-backup-settings.path
    systemctl daemon-reload
    systemctl enable automaton-backup.timer automaton-backup-request.path automaton-backup-settings.path automaton-backup-restore.path >/dev/null
    systemctl restart automaton-backup.timer
    systemctl start automaton-backup-request.path automaton-backup-settings.path automaton-backup-restore.path
    if [[ -f "$install_dir/restore-check.sh" ]]; then
        bash "$install_dir/restore-check.sh" --install-dir "$install_dir" --install-timer || echo 'Warning: restore checks could not be enabled.' >&2
    fi
    echo "Nightly backups enabled (automaton-backup.timer) at $nightly_time UTC; keeping the newest $keep in $backup_root."
}

# Only the public key (backup-recipient) needs to live on the server. A new private key stays in the root-only secrets/backup-key
# and is never printed: setup shows it once to the first administrator through a copy in the handover folder, and
# confirming that step deletes both; restoring needs it from the administrator's password manager (restore.sh --key <file>).
offer_key_to_setup() {
    install -d -m 0700 "$key_handover_dir"
    install -m 0600 "$identity_file" "$key_handover_dir/backup-key"
}

remove_confirmed_key() {
    # An original removed by hand must not leave the setup copy behind (#2208).
    [[ -e "$identity_file" ]] || rm -f -- "$key_handover_dir/backup-key" "$key_handover_dir/confirmed"
    [[ -f "$key_handover_dir/confirmed" ]] || return 0
    rm -f -- "$identity_file" "$key_handover_dir/backup-key" "$key_handover_dir/confirmed"
}

initialize_backup_key() {
    if [[ -s "$recipient_file" && ! -L "$recipient_file" ]]; then
        return 0
    fi
    docker pull --quiet "$age_image" >/dev/null 2>&1 || { echo 'Could not pull the pinned age image.' >&2; return 1; }
    install -d -m 0700 "$config_dir/secrets"
    local recipient
    if [[ -s "$identity_file" && ! -L "$identity_file" ]]; then
        recipient=$(docker run --rm -v "$config_dir/secrets:/keys:ro" "$age_image" age-keygen -y /keys/backup-key)
        [[ "$recipient" =~ ^age1[0-9a-z]+$ ]] || { echo 'Could not read the encrypted backup recipient.' >&2; return 1; }
    else
        local generated temporary_identity="$config_dir/secrets/.backup-key.partial"
        generated=$(docker run --rm -v "$config_dir/secrets:/keys" "$age_image" age-keygen -o /keys/.backup-key.partial 2>&1 >/dev/null)
        recipient=$(sed -n 's/^Public key: //p' <<< "$generated")
        [[ "$recipient" =~ ^age1[0-9a-z]+$ ]] || { rm -f -- "$temporary_identity"; echo 'Could not initialize the encrypted backup key.' >&2; return 1; }
        chmod 0600 "$temporary_identity"
        mv -- "$temporary_identity" "$identity_file"
        offer_key_to_setup
        echo 'The backup key is kept in the root-only file secrets/backup-key until the first administrator saves it in Studio.' >&2
        printf '%s\n' "$recipient" > "$recipient_file"
        chmod 0644 "$recipient_file"
        return 0
    fi
    printf '%s\n' "$recipient" > "$recipient_file"
    chmod 0644 "$recipient_file"
}

# app-data:begin
# Apps keep files outside the database: web apps and Actions in workspace/data/<appId> of each Runner
# workspace volume on this host (declared storage mounts live inside it), Compose apps in the named
# volumes of their Compose project. Each is archived on its own so one app can be restored alone.
# Running containers of the app are paused (frozen, not stopped) while its data is copied.
app_guid='^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
paused_containers=()
resume_paused() {
    if ((${#paused_containers[@]})); then docker unpause "${paused_containers[@]}" >/dev/null 2>&1 || true; fi
    paused_containers=()
}
# archive_volume <label filter of containers to pause> <volume> <subdirectory> <output file> <helper image>
archive_volume() {
    local filter="$1" volume="$2" subdir="$3" out="$4" helper="$5" status=0
    mapfile -t paused_containers < <(docker ps -q --filter status=running --filter "label=$filter")
    if ((${#paused_containers[@]})); then docker pause "${paused_containers[@]}" >/dev/null || status=1; fi
    if ((status == 0)); then
        docker run --rm --user 0:0 --entrypoint sh -v "$volume:/v:ro" "$helper" -ec 'tar -C "/v/$1" -cf - .' _ "$subdir" \
            < /dev/null | gzip > "$out" || status=1
    fi
    resume_paused
    ((status == 0)) && tar -tzf "$out" > /dev/null
}
# backup_app_data <backup directory> <helper image with sh and tar> <server compose project>
backup_app_data() {
    local working="$1" helper="$2" server_project="$3" count=0 volume app project short
    mkdir -m 0700 "$working/app-data"
    local manifest="$working/app-data/manifest.tsv"
    : > "$manifest"
    while read -r volume; do
        [[ -n "$volume" ]] || continue
        while read -r app; do
            [[ "$app" =~ $app_guid ]] || continue
            count=$((count + 1))
            archive_volume "com.automaton.app-id=$app" "$volume" "workspace/data/$app" "$working/app-data/$count.tar.gz" "$helper" \
                || { echo "Could not back up the data of app $app." >&2; return 1; }
            printf 'web\t%s\t%s\t%s\t%s\n' "$app" "$volume" "workspace/data/$app" "$count.tar.gz" >> "$manifest"
        done < <(docker run --rm --user 0:0 --entrypoint sh -v "$volume:/v:ro" "$helper" -c 'ls -1 /v/workspace/data 2>/dev/null || true' < /dev/null)
    done < <(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume)
    while read -r volume project short; do
        [[ -n "$volume" && -n "$project" && "$project" != "$server_project" ]] || continue
        count=$((count + 1))
        archive_volume "com.docker.compose.project=$project" "$volume" . "$working/app-data/$count.tar.gz" "$helper" \
            || { echo "Could not back up volume $volume of Compose app $project." >&2; return 1; }
        printf 'compose\t%s\t%s\t%s\t%s\n' "$project" "$volume" "$short" "$count.tar.gz" >> "$manifest"
    done < <(docker volume ls --filter label=com.docker.compose.project --format '{{.Name}} {{.Label "com.docker.compose.project"}} {{.Label "com.docker.compose.volume"}}')
    echo "Backed up the data of $count app volume(s)."
}
# app-data:end

# warnings:begin
# backup_warnings <backup directory> <helper image> <server compose project> <previous backup directory or empty>
# Writes warnings.txt (one line per warning). A warning never fails the backup.
backup_warnings() {
    local working="$1" helper="$2" server_project="$3" previous="$4" out="$1/warnings.txt"
    : > "$out"
    local manifest="$working/app-data/manifest.tsv" container app project label type name source dest mount_source
    local mount_points covered=" $(cut -f3 "$manifest" | sort -u | tr '\n' ' ')" covered_binds=() kind id vol sub mp
    while IFS=$'\t' read -r kind id vol sub _; do
        [[ "$kind" == web ]] || continue
        mp=$(docker volume inspect --format '{{.Mountpoint}}' "$vol" 2>/dev/null) || continue
        [[ -n "$mp" ]] && covered_binds+=("$mp/$sub")
    done < "$manifest"
    while IFS=$'\x1f' read -r container app project; do
        [[ -n "$container" && "$project" != "$server_project" ]] || continue
        label=${app:-$project}
        mount_points=$(docker inspect --format '{{range .Mounts}}{{.Destination}}{{"\n"}}{{end}}' "$container" 2>/dev/null)
        while IFS=$'\x1f' read -r type name source dest; do
            [[ "$dest" =~ ^/(tmp|var/tmp|run|var/run|proc|sys|dev)(/|$) ]] && continue
            [[ "$type" == volume || "$type" == bind ]] || continue
            [[ "$type" == volume && "$covered" == *" $name "* ]] && continue
            if [[ "$type" == bind ]]; then
                local b skip=0
                for b in "${covered_binds[@]}"; do [[ "$source" == "$b" || "$source" == "$b"/* ]] && skip=1; done
                ((skip)) && continue
            fi
            mount_source=$source
            [[ "$type" == volume ]] && mount_source=$name
            if [[ -n $(docker run --rm --user 0:0 --entrypoint sh -v "$mount_source:/v:ro" "$helper" -c 'find /v -type f 2>/dev/null | head -n1' < /dev/null 2>/dev/null) ]]; then
                echo "App $label keeps files in $dest, which the backup does not cover." >> "$out"
            fi
        done < <(docker inspect --format '{{range .Mounts}}{{if .RW}}{{.Type}}{{"\x1f"}}{{.Name}}{{"\x1f"}}{{.Source}}{{"\x1f"}}{{.Destination}}{{"\n"}}{{end}}{{end}}' "$container" 2>/dev/null)
        if docker diff "$container" 2>/dev/null | awk -v mounts="$mount_points" 'BEGIN { split(mounts, m, "\n") } $1 == "A" || $1 == "C" { for (i in m) if (m[i] != "" && ($2 == m[i] || index($2, m[i] "/") == 1 || index(m[i], $2 "/") == 1)) next; if ($2 !~ /^\/(tmp|var\/tmp|run|var\/run|proc|sys|dev|etc)(\/|$)/ && $2 !~ /^\/(var)?$/) found = 1 } END { exit !found }'; then
            echo "App $label keeps files in its container layer, which the backup does not cover." >> "$out"
        fi
    done < <(docker ps --format '{{.ID}}{{"\x1f"}}{{.Label "com.automaton.app-id"}}{{"\x1f"}}{{.Label "com.docker.compose.project"}}' | awk -F'\x1f' '$2 != "" || $3 != ""')
    awk '!seen[$0]++' "$out" > "$out.tmp" && mv -- "$out.tmp" "$out"
    if [[ -n "$previous" ]]; then
        python3 - "$previous" "$working" >> "$out" <<'PY' || true
import os, sys
def sizes(path):
    apps = {}
    try:
        for line in open(os.path.join(path, 'app-data', 'manifest.tsv')):
            f = line.rstrip('\n').split('\t')
            if len(f) == 5:
                apps[f[1]] = apps.get(f[1], 0) + os.path.getsize(os.path.join(path, 'app-data', f[4]))
    except OSError:
        pass
    return apps
old, new = sizes(sys.argv[1]), sizes(sys.argv[2])
for app in sorted(old):
    if app not in new:
        print(f'App {app} was in the previous backup and is missing from this one.')
    elif old[app] > 0 and new[app] * 2 < old[app]:
        print(f'The data of app {app} shrank by more than half since the previous backup.')
try:
    before, after = os.path.getsize(os.path.join(sys.argv[1], 'database.dump')), os.path.getsize(os.path.join(sys.argv[2], 'database.dump'))
    if after * 2 < before:
        print('The database dump shrank by more than half since the previous backup.')
except OSError:
    pass
PY
    fi
    return 0
}
# warnings:end

# remote-apps:begin
# Apps whose Runner is on another machine: their data is not in this backup. A Runner is local when a
# workspace volume of its installation exists on this host, so with none here every Runner is elsewhere. Writes remote-apps.tsv (app id, app name, Runner name)
# and one warning per app. Never fails the backup.
remote_apps() {
    local working="$1" volumes id ids='' elsewhere='' app name runner
    : > "$working/remote-apps.tsv"
    volumes=$(docker volume ls --filter label=automaton.resource=machine-workspace-volume --format '{{.Label "automaton.installation-id"}}') || return 0
    while read -r id; do
        [[ "$id" =~ ^[A-Za-z0-9._-]+$ ]] && ids+="${ids:+,}'$id'"
    done <<< "$volumes"
    [[ -z "$ids" ]] || elsewhere=" AND r.\"InstallationId\" NOT IN ($ids)"
    "${compose[@]}" exec -T postgres psql -U automaton -d automaton -At -F $'\t' -c \
        "SELECT DISTINCT w.\"Id\", w.\"Name\", r.\"Name\" FROM \"AppDeploymentTargets\" t JOIN \"WebApps\" w ON w.\"Id\" = t.\"WebAppId\" JOIN \"Runners\" r ON r.\"Id\" = t.\"ExecutionRunnerId\" WHERE r.\"InstallationId\" <> ''$elsewhere ORDER BY 2" \
        < /dev/null 2> /dev/null | tr -d '\r' > "$working/remote-apps.tsv" || { : > "$working/remote-apps.tsv"; return 0; }
    while IFS=$'\t' read -r app name runner; do
        [[ "$app" =~ $app_guid ]] || continue
        echo "App $name runs on another machine (Runner $runner), so the backup does not cover its data." | tee -a "$working/warnings.txt"
    done < "$working/remote-apps.tsv"
    return 0
}
# remote-apps:end

stopped_or_running_worker() {
    # A Worker hidden by a compose profile is unknown to compose, but its container still holds the keys.
    docker ps -aq --filter "label=com.docker.compose.project=$(docker inspect --format '{{index .Config.Labels "com.docker.compose.project"}}' "$1")" --filter label=com.docker.compose.service=worker | head -n1
}

take_backup() {
    install -d -m 0700 "$install_dir/backups" "$backup_root"
    local name="automaton-$(date -u +%Y%m%dT%H%M%SZ)"
    local working="$backup_root/.$name.partial"
    rm -rf -- "$working"
    mkdir -m 0700 "$working"
    local api worker
    api=$("${compose[@]}" ps -aq api)
    [[ -n "$api" ]] || { echo 'The API container is missing, so its Data Protection keys cannot be backed up. Start the server once (docker compose up -d api) or restore from an earlier backup; nothing was changed.' >&2; return 1; }
    worker=$(stopped_or_running_worker "$api")
    [[ -n "$worker" ]] || { echo 'The Worker container is missing, so its Data Protection keys cannot be backed up. Create it (docker compose create worker) or restore from an earlier backup; nothing was changed.' >&2; return 1; }
    "${compose[@]}" exec -T postgres pg_dump -U automaton -d automaton --format=custom --compress=6 < /dev/null > "$working/database.dump"
    # pg_restore --list fails on a truncated or corrupt custom-format archive.
    "${compose[@]}" exec -T postgres pg_restore --list < "$working/database.dump" > /dev/null || { echo 'The database dump did not complete.' >&2; return 1; }
    "${compose[@]}" exec -T postgres pg_restore --data-only -f - < "$working/database.dump" \
        | awk '/^COPY / { name = $2; gsub(/"/, "", name); if (name ~ /^public\./) { sub(/^public\./, "", name); rows[name] = 0; current = name } else current = ""; next } /^\\\.$/ { current = ""; next } current != "" { rows[current]++ } END { for (t in rows) print t, rows[t] }' \
        | LC_ALL=C sort > "$working/table-counts.txt"
    [[ -s "$working/table-counts.txt" ]] || { echo 'The row counts of the database dump could not be read.' >&2; return 1; }
    docker cp "$api:/app/data-protection-keys/." - | gzip > "$working/api-keys.tar.gz"
    docker cp "$worker:/app/data-protection-keys/." - | gzip > "$working/worker-keys.tar.gz"
    for archive in api-keys worker-keys; do tar -tzf "$working/$archive.tar.gz" >/dev/null; done
    local server_project helper
    server_project=$(docker inspect --format '{{index .Config.Labels "com.docker.compose.project"}}' "$api")
    helper=$(docker inspect --format '{{.Config.Image}}' "$api")
    backup_app_data "$working" "$helper" "$server_project"
    local previous
    previous=$(list_backups | head -n1)
    backup_warnings "$working" "$helper" "$server_project" "${previous:+$backup_root/$previous}"
    remote_apps "$working"
    cp "$install_dir/version" "$working/version" 2>/dev/null || true
    [[ -z "$safety" ]] || : > "$working/safety"
    (cd "$working" && sha256sum database.dump table-counts.txt api-keys.tar.gz worker-keys.tar.gz $(find app-data -type f | sort) > SHA256SUMS && sha256sum -c --quiet SHA256SUMS)
    mv -- "$working" "$backup_root/$name"
    if [[ -n "$age_image" ]]; then
        [[ "$age_image" =~ @sha256:[0-9a-f]{64}$ ]] || { echo 'The release manifest has an invalid pinned age image.' >&2; return 1; }
        initialize_backup_key
        local archive="$backup_root/$name.tar.age" temporary="$backup_root/.$name.tar.age.partial"
        if ! tar -C "$backup_root" -cf - "$name" | docker run --rm -i "$age_image" age -r "$(cat "$recipient_file")" > "$temporary"; then
            rm -f -- "$temporary"
            return 1
        fi
        chmod 0600 "$temporary"
        mv -- "$temporary" "$archive"
    else
        echo 'Warning: the release has no pinned age image; this backup is not encrypted.' >&2
    fi
    echo "Backup saved: $backup_root/$name ($(du -sh "$backup_root/$name" | cut -f1))"
    # Rotate only backups this script created; safety backups (taken before a restore) never count toward the number kept.
    list_backups | while read -r old; do
        [[ -f "$backup_root/$old/safety" ]] && echo "safety $old" || echo "nightly $old"
    done | awk -v keep="$keep" -v max_safety="$max_safety_backups" '{ n[$1]++; limit = ($1 == "safety") ? max_safety : keep; if (n[$1] > limit) print $2 }' | while read -r old; do
        [[ "$old" =~ $name_pattern ]] && rm -rf -- "${backup_root:?}/$old" "${backup_root:?}/$old.tar.age" && echo "Removed old backup: $old"
    done
}

case "$mode" in
    timer) install_timer ;;
    settings) apply_settings ;;
    list) list_backups ;;
    backup)
        exec 9>"${AUTOMATON_BACKUP_LOCK_FILE:-/run/lock/automaton-backup.lock}"
        flock -w "${AUTOMATON_BACKUP_LOCK_WAIT:-3600}" 9 || { echo 'Another backup is running.' >&2; exit 1; }
        # Lets the API refuse a server restart while this backup runs (the status directory is mounted read-only into it).
        install -d -m 0755 "$status_dir" && : > "$status_dir/backup.running"
        trap 'resume_paused; rm -f -- "$status_dir/backup.running"' EXIT
        if take_backup; then
            write_status true ''
            # The first backup is proven right away; later checks follow the timer.
            if [[ -f "$install_dir/restore-check.sh" ]] && ! grep -q '"restoreCheck": {' "$status_dir/backup.json" 2>/dev/null; then
                systemctl start --no-block automaton-restore-check.service >/dev/null 2>&1 || true
            fi
        else
            write_status false 'The last backup failed. Run: sudo journalctl -u automaton-backup.service'
            exit 1
        fi
        ;;
esac
