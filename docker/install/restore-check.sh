#!/usr/bin/env bash
# Prove the latest backup restores: restore its database.dump into a throwaway PostgreSQL (no network), compare table and row
# counts with the backup's table-counts.txt, read every app-data archive to the end, and record the result in status/backup.json.
#
#   restore-check.sh                  run one check now
#   restore-check.sh --apply-settings apply a change of the setting or schedule requested from Studio or an app
#   restore-check.sh --install-timer  install the weekly timer and the unit that runs a check requested from Studio or the CLI
set -euo pipefail
umask 077

install_dir=/opt/automaton-server
mode=check
while (($#)); do
    case "$1" in
        --install-dir) install_dir="${2:?Missing installation directory}"; shift 2 ;;
        --install-timer) mode=timer; shift ;;
        --apply-settings) mode=settings; shift ;;
        --help) sed -n '2,6p' "$0"; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done
[[ $EUID -eq 0 || ( $mode != timer && $mode != settings ) ]] || { echo 'Run as root (sudo).' >&2; exit 1; }
[[ -r "$install_dir/release.env" && -r "$install_dir/.env" ]] || { echo "No Automaton installation found in $install_dir." >&2; exit 1; }

backup_root="$install_dir/backups/nightly"
config_dir=$(grep -m1 '^CONFIG_DIR=' "$install_dir/.env" | cut -d= -f2-)
config_dir=${config_dir:-/etc/automaton}
status_dir="$config_dir/status"
request_dir=${AUTOMATON_BACKUP_REQUEST_DIR:-/var/lib/automaton/backup/requests}
settings_file="$config_dir/restore-check-settings"
settings_request="$request_dir/restore-check-settings.json"
identity_file="$config_dir/secrets/backup-key"
postgres_image=$(grep -m1 '^POSTGRES_IMAGE=' "$install_dir/release.env" | cut -d= -f2-)
age_image=$(grep -m1 '^AGE_IMAGE=' "$install_dir/release.env" | cut -d= -f2- || true)
history_limit=90
name_pattern='^automaton-[0-9]{8}T[0-9]{6}Z$'
compose=(docker compose --project-directory "$install_dir" --env-file "$install_dir/release.env" --env-file "$install_dir/.env" -f "$install_dir/compose.yaml")
[[ ! -f "$install_dir/compose.override.yaml" ]] || compose+=(-f "$install_dir/compose.override.yaml")

# settings:begin
# check=on|off and schedule=daily|weekly|monthly live in one file that updates never rewrite; the default is on, weekly.
load_settings() {
    local file="$1" saved_check='' saved_schedule=''
    if [[ -f "$file" && ! -L "$file" ]]; then
        saved_check=$(sed -n 's/^check=//p' "$file" | head -1)
        saved_schedule=$(sed -n 's/^schedule=//p' "$file" | head -1)
    fi
    [[ "$saved_check" == off ]] || saved_check=on
    [[ "$saved_schedule" =~ ^(daily|weekly|monthly)$ ]] || saved_schedule=weekly
    check_setting=$saved_check
    schedule=$saved_schedule
}
# settings:end

# The API only drops restore-check-settings.json; this root unit validates it again before anything is saved.
apply_settings() {
    local request values new_check new_schedule
    request=$(cat -- "$settings_request" 2>/dev/null) || true
    rm -f -- "$settings_request"
    values=$(python3 -c 'import json, sys; d = json.loads(sys.argv[1]); print(d.get("check", ""), d.get("schedule", ""))' "$request" 2>/dev/null) \
        || { echo 'Ignored an unreadable restore check settings request.' >&2; return 1; }
    read -r new_check new_schedule <<<"$values"
    [[ "$new_check" =~ ^(on|off)$ && "$new_schedule" =~ ^(daily|weekly|monthly)$ ]] \
        || { echo 'Ignored an invalid restore check settings request.' >&2; return 1; }
    printf 'check=%s\nschedule=%s\n' "$new_check" "$new_schedule" > "$settings_file.tmp"
    mv -f -- "$settings_file.tmp" "$settings_file"
    install_timer
    if [[ "$new_check" == off ]]; then
        record off 'Restore checks are switched off.' '' '' '' '' '' false
    else
        record_settings
    fi
}

# Keeps backup.json in step with the saved setting, schedule and next run without adding a result.
record_settings() {
    local next_raw next_run=''
    next_raw=$(systemctl show automaton-restore-check.timer -p NextElapseUSecRealtime --value 2>/dev/null || true)
    if [[ -n "$next_raw" && "$next_raw" != n/a ]]; then
        next_run=$(date -u -d "$next_raw" +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || true)
    fi
    install -d -m 0755 "$status_dir"
    python3 - "$status_dir/backup.json" "$next_run" "$schedule" <<'PY'
import json, os, sys, tempfile
target, next_run, schedule = sys.argv[1:]
try:
    status = json.load(open(target))
except (OSError, ValueError):
    status = {}
current = status.get('restoreCheck') or {}
current.update(enabled=True, schedule=schedule, nextRunAt=next_run or None)
if current.get('state') == 'off':
    current['state'] = 'pending'
    current['message'] = 'Restore checks are switched on; the next run is scheduled.'
status['restoreCheck'] = current
fd, temporary = tempfile.mkstemp(dir=os.path.dirname(target))
with os.fdopen(fd, 'w') as stream:
    json.dump(status, stream, indent=2)
os.chmod(temporary, 0o644)
os.replace(temporary, target)
PY
}

install_timer() {
    load_settings "$settings_file"
    cat > /etc/systemd/system/automaton-restore-check.service <<UNIT
[Unit]
Description=Prove the latest Automaton backup restores
After=docker.service
Requires=docker.service

[Service]
Type=oneshot
Nice=19
IOSchedulingClass=idle
ExecStart=/usr/bin/env bash $install_dir/restore-check.sh --install-dir $install_dir
UNIT
    cat > /etc/systemd/system/automaton-restore-check.timer <<UNIT
[Unit]
Description=Run the Automaton restore check on a schedule

[Timer]
OnCalendar=$schedule
RandomizedDelaySec=2h
Persistent=true

[Install]
WantedBy=timers.target
UNIT
    install -d -m 0700 "$request_dir"
    cat > /etc/systemd/system/automaton-restore-check-request.service <<UNIT
[Unit]
Description=Start an Automaton restore check requested from Studio or the CLI
After=docker.service
Wants=docker.service
StartLimitIntervalSec=0

[Service]
Type=oneshot
ExecStartPre=/bin/rm -rf -- $request_dir/restore-check.json
ExecStart=/usr/bin/systemctl start automaton-restore-check.service
UNIT
    cat > /etc/systemd/system/automaton-restore-check-request.path <<UNIT
[Unit]
Description=Watch for Automaton restore check requests

[Path]
PathExists=$request_dir/restore-check.json
Unit=automaton-restore-check-request.service
TriggerLimitIntervalSec=0

[Install]
WantedBy=multi-user.target
UNIT
    cat > /etc/systemd/system/automaton-restore-check-settings.service <<UNIT
[Unit]
Description=Apply restore check settings requested from Studio or an app

[Service]
Type=oneshot
ExecStart=/usr/bin/env bash $install_dir/restore-check.sh --install-dir $install_dir --apply-settings
UNIT
    cat > /etc/systemd/system/automaton-restore-check-settings.path <<UNIT
[Unit]
Description=Watch for Automaton restore check settings requests

[Path]
PathExists=$settings_request
Unit=automaton-restore-check-settings.service
TriggerLimitIntervalSec=0

[Install]
WantedBy=multi-user.target
UNIT
    chmod 0644 /etc/systemd/system/automaton-restore-check-settings.service /etc/systemd/system/automaton-restore-check-settings.path
    chmod 0644 /etc/systemd/system/automaton-restore-check{,-request}.service /etc/systemd/system/automaton-restore-check.timer /etc/systemd/system/automaton-restore-check-request.path
    systemctl daemon-reload
    systemctl enable automaton-restore-check.timer automaton-restore-check-request.path automaton-restore-check-settings.path >/dev/null
    systemctl restart automaton-restore-check.timer
    systemctl start automaton-restore-check-request.path automaton-restore-check-settings.path
    echo "Restore checks enabled (automaton-restore-check.timer, $schedule)."
}

# record <state> <message> <backup name> <checks, one per line> <tables> <apps> <restore seconds> <encrypted tested: true|false>
record() {
    local next_raw next_run=''
    next_raw=$(systemctl show automaton-restore-check.timer -p NextElapseUSecRealtime --value 2>/dev/null || true)
    if [[ -n "$next_raw" && "$next_raw" != n/a ]]; then
        next_run=$(date -u -d "$next_raw" +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || true)
    fi
    install -d -m 0755 "$status_dir"
    python3 - "$status_dir/backup.json" "$history_limit" "$next_run" "$schedule" "$@" <<'PY'
import json, os, sys, tempfile
from datetime import datetime, timezone
target, limit, next_run, schedule, state, message, backup, checks, tables, apps, seconds, encrypted = sys.argv[1:]
try:
    status = json.load(open(target))
except (OSError, ValueError):
    status = {}
previous = status.get('restoreCheck') or {}
result = {
    'state': state,
    'checkedAt': datetime.now(timezone.utc).isoformat(timespec='seconds').replace('+00:00', 'Z'),
    'message': message,
    'backup': backup or None,
    'checks': [line for line in checks.split('\n') if line],
    'tables': int(tables) if tables else None,
    'apps': int(apps) if apps else None,
    'restoreSeconds': int(seconds) if seconds else None,
    'encryptedFileTested': encrypted == 'true',
}
history = [result] + list(previous.get('history', []))
status['restoreCheck'] = dict(result, enabled=state != 'off', schedule=schedule, nextRunAt=next_run or None, history=history[:int(limit)])
fd, temporary = tempfile.mkstemp(dir=os.path.dirname(target))
with os.fdopen(fd, 'w') as stream:
    json.dump(status, stream, indent=2)
os.chmod(temporary, 0o644)
os.replace(temporary, target)
PY
}

list_backups() {
    [[ -d "$backup_root" ]] || return 0
    find "$backup_root" -mindepth 1 -maxdepth 1 -type d -regextype posix-extended -regex ".*/automaton-[0-9]{8}T[0-9]{6}Z" -printf '%f\n' | sort -r
}

# app_sizes <backup directory>: "<id> <bytes>" per app
app_sizes() {
    python3 - "$1" <<'PY'
import os, sys
apps = {}
manifest = os.path.join(sys.argv[1], 'app-data', 'manifest.tsv')
for line in (open(manifest) if os.path.isfile(manifest) else []):
    f = line.rstrip('\n').split('\t')
    if len(f) == 5:
        apps[f[1]] = apps.get(f[1], 0) + os.path.getsize(os.path.join(sys.argv[1], 'app-data', f[4]))
for app, size in sorted(apps.items()):
    print(app, size)
PY
}

table_counts_sql="select table_name || ' ' || (xpath('/row/c/text()', query_to_xml(format('select count(*) as c from %I.%I', table_schema, table_name), false, true, '')))[1]::text from information_schema.tables where table_schema = 'public' and table_type = 'BASE TABLE' order by 1"

throwaway=''
throwaway_volume=''
workdir=''
remove_throwaway() {
    [[ -z "$throwaway" ]] || docker rm -f -v "$throwaway" >/dev/null 2>&1 || true
    [[ -z "$throwaway_volume" ]] || docker volume rm -f "$throwaway_volume" >/dev/null 2>&1 || true
    throwaway=''; throwaway_volume=''
}
remove_all() { remove_throwaway; [[ -z "$workdir" ]] || rm -rf -- "$workdir"; }

# Sets failure to the first failing check; checks_done collects what passed.
failure=''
checks_done=''
passed() { checks_done+="$1"$'\n'; }
fail_check() { [[ -n "$failure" ]] || failure="$1"; return 1; }

# check_files <backup directory> <previous backup directory or empty>
check_files() {
    local dir="$1" previous="$2" archives=0 line app size old
    (cd "$dir" && sha256sum -c --quiet SHA256SUMS >/dev/null 2>&1) || { fail_check 'The checksums of the backup do not match (SHA256SUMS).'; return 1; }
    passed 'SHA256SUMS verified'
    while IFS=$'\t' read -r _ _ _ _ file; do
        [[ -n "$file" ]] || continue
        archives=$((archives + 1))
        [[ -s "$dir/app-data/$file" ]] || { fail_check "The app-data archive $file is empty."; return 1; }
        line=$(tar -tzf "$dir/app-data/$file" 2>/dev/null | wc -l) || { fail_check "The app-data archive $file cannot be read to the end."; return 1; }
        ((line > 0)) || { fail_check "The app-data archive $file has no files in it."; return 1; }
    done < <(cat "$dir/app-data/manifest.tsv" 2>/dev/null)
    [[ -f "$dir/app-data/manifest.tsv" ]] || { passed 'no app data in this backup'; return 0; }
    passed "$archives app-data archive(s) read to the end"
    if [[ -n "$previous" && -f "$dir/app-data/manifest.tsv" && -f "$backup_root/$previous/app-data/manifest.tsv" ]]; then
        while read -r app size; do
            old=$(app_sizes "$backup_root/$previous" | awk -v a="$app" '$1 == a { print $2 }')
            if [[ -n "$old" ]] && ((old > 0 && size * 2 < old)); then
                fail_check "The data of app $app is less than half the size of the previous backup."; return 1
            fi
        done < <(app_sizes "$dir")
    fi
    passed 'app-data sizes plausible against the previous backup'
}

# restore_and_compare <database.dump>: sets restored_tables and restore_seconds
restore_and_compare() {
    local dump="$1" backup_dir started ready=0 restored name rows_expected rows_restored expected
    backup_dir=$(dirname "$dump")
    throwaway_volume="automaton-restore-check-$$"
    throwaway="automaton-restore-check-$$"
    docker volume create --label automaton.resource=restore-check "$throwaway_volume" >/dev/null
    docker run -d --name "$throwaway" --label automaton.resource=restore-check --network none --cpu-shares 128 --blkio-weight 10 \
        -v "$throwaway_volume:/var/lib/postgresql/data" -e POSTGRES_USER=automaton -e POSTGRES_DB=automaton -e POSTGRES_HOST_AUTH_METHOD=trust \
        "$postgres_image" >/dev/null 2>&1 || { fail_check 'The throwaway database could not be started.'; return 1; }
    for _ in $(seq 1 90); do
        if docker exec "$throwaway" pg_isready -U automaton -d automaton -h /var/run/postgresql >/dev/null 2>&1 \
            && docker exec "$throwaway" psql -U automaton -d automaton -Atc 'select 1' >/dev/null 2>&1; then ready=1; fi
        # The image restarts its server once after initialising; two answers in a row mean it is the final one.
        if ((ready)); then sleep 2; docker exec "$throwaway" psql -U automaton -d automaton -Atc 'select 1' >/dev/null 2>&1 && break; ready=0; fi
        sleep 2
    done
    ((ready)) || { fail_check 'The throwaway database did not start.'; return 1; }
    started=$(date +%s)
    docker exec -i "$throwaway" pg_restore -U automaton -d automaton --no-owner --exit-on-error < "$dump" >/dev/null 2>"$workdir/restore.err" \
        || { fail_check 'The database dump does not restore.'; return 1; }
    restore_seconds=$(($(date +%s) - started))
    passed 'database.dump restored into a throwaway database'
    restored=$(docker exec "$throwaway" psql -U automaton -d automaton -Atc "$table_counts_sql" | LC_ALL=C sort) || { fail_check 'The restored database cannot be read.'; return 1; }
    restored_tables=$(grep -c . <<< "$restored" || true)
    if [[ ! -f "$backup_dir/table-counts.txt" ]]; then
        passed "$restored_tables tables restored, row counts not compared (this backup has no table-counts.txt)"; return 0
    fi
    expected=$(LC_ALL=C sort "$backup_dir/table-counts.txt")
    [[ "$(cut -d' ' -f1 <<< "$expected")" == "$(cut -d' ' -f1 <<< "$restored")" ]] || { fail_check 'The restored tables differ from the tables in the backup.'; return 1; }
    while read -r name rows_expected; do
        rows_restored=$(awk -v n="$name" '$1 == n { print $2 }' <<< "$restored")
        if ((rows_restored < rows_expected)); then
            fail_check "Table $name has $rows_restored rows in the restore and $rows_expected in the backup."; return 1
        fi
    done <<< "$expected"
    passed "$restored_tables tables and their row counts match the backup"
}

# open_encrypted <backup name>: decrypt that backup's .tar.age into the working folder (needs the backup key on the host)
open_encrypted() {
    local name="$1"
    mkdir -m 0700 "$workdir/age"
    docker run --rm -i --network none -v "$identity_file:/key:ro" "$age_image" age -d -i /key < "$backup_root/$name.tar.age" | tar -C "$workdir/age" -xf - || return 1
    [[ -d "$workdir/age/$name" ]]
}

skip() { record skipped "$1" '' '' '' '' '' false; echo "Restore check skipped: $1"; exit 0; }

run_check() {
    load_settings "$settings_file"
    if [[ "$check_setting" == off ]]; then record off 'Restore checks are switched off.' '' '' '' '' '' false; exit 0; fi

    exec 7>"${AUTOMATON_RESTORE_CHECK_LOCK_FILE:-/run/lock/automaton-restore-check.lock}"
    flock -n 7 || { echo 'Another restore check is running.'; exit 0; }
    exec 8>"${AUTOMATON_LOCK_FILE:-/run/lock/automaton-install.lock}"
    flock -n 8 || skip 'An installation, update or restore is running.'
    exec 9>"${AUTOMATON_BACKUP_LOCK_FILE:-/run/lock/automaton-backup.lock}"
    flock -w "${AUTOMATON_RESTORE_CHECK_LOCK_WAIT:-120}" 9 || skip 'A backup is running.'

    local name previous dir needed free load cpus
    name=$(list_backups | head -n1)
    previous=$(list_backups | sed -n 2p)
    [[ -n "$name" ]] || skip 'There is no backup yet.'
    dir="$backup_root/$name"
    needed=$(du -sk "$dir" | cut -f1)
    free=$(df -Pk "$install_dir" | awk 'NR == 2 { print $4 }')
    ((free > needed * 2)) || skip 'Not enough free disk space to restore the latest backup.'
    load=$(cut -d. -f1 /proc/loadavg)
    cpus=$(nproc)
    ((load < cpus * 2)) || skip 'The server is busy.'

    workdir=$(mktemp -d "$backup_root/.restore-check.XXXXXX")
    trap remove_all EXIT
    restored_tables=0
    restore_seconds=''
    local encrypted=false
    if check_files "$dir" "$previous" && restore_and_compare "$dir/database.dump"; then
        if [[ -f "$backup_root/$name.tar.age" && -s "$identity_file" && -n "$age_image" ]]; then
            if open_encrypted "$name"; then
                remove_throwaway
                if check_files "$workdir/age/$name" "$previous" && restore_and_compare "$workdir/age/$name/database.dump"; then
                    encrypted=true; passed 'encrypted file decrypted and checked'
                fi
            else
                fail_check 'The encrypted backup file cannot be decrypted.'
            fi
        else
            passed 'encrypted file not tested'
        fi
    fi
    remove_throwaway
    local apps
    apps=''
    [[ ! -f "$dir/app-data/manifest.tsv" ]] || apps=$(app_sizes "$dir" | grep -c . || true)
    if [[ -n "$failure" ]]; then
        record failed "$failure" "$name" "$checks_done" '' '' "$restore_seconds" false
        echo "Restore check failed: $failure" >&2
        exit 1
    fi
    record proven "Restored the latest backup and checked it." "$name" "$checks_done" "$restored_tables" "$apps" "$restore_seconds" "$encrypted"
    echo "Restore check passed for $name."
}

case "$mode" in
    timer) install_timer ;;
    settings) apply_settings ;;
    check) load_settings "$settings_file"; run_check ;;
esac
