#!/usr/bin/env bash
# restore-check.sh against a real throwaway PostgreSQL (needs a Docker daemon and the postgres and alpine images). Builds its own
# e2e-test-* compose project as the "live" server and removes it.
#   scripts/tests/restore-check-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
tag=e2e-test-rc$$
image=${POSTGRES_IMAGE:-postgres:16}
cleanup() {
    docker compose -p "$tag" -f "$work/install/compose.yaml" --env-file "$work/install/release.env" down -v >/dev/null 2>&1 || true
    rm -rf -- "$work"
}
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

install=$work/install config=$work/config backups=$install/backups/nightly
mkdir -p "$install" "$config/status" "$backups" "$work/requests"
printf 'POSTGRES_IMAGE=%s\n' "$image" > "$install/release.env"
printf 'CONFIG_DIR=%s\n' "$config" > "$install/.env"
cat > "$install/compose.yaml" <<YAML
name: $tag
services:
  postgres:
    image: \${POSTGRES_IMAGE}
    environment: {POSTGRES_USER: automaton, POSTGRES_DB: automaton, POSTGRES_HOST_AUTH_METHOD: trust}
YAML
cp "$repo/docker/install/restore-check.sh" "$install/"
compose=(docker compose --project-directory "$install" --env-file "$install/release.env" --env-file "$install/.env" -f "$install/compose.yaml")
"${compose[@]}" up -d >/dev/null
for _ in $(seq 1 60); do
    "${compose[@]}" exec -T postgres psql -U automaton -d automaton -Atc 'select 1' >/dev/null 2>&1 && sleep 3 && "${compose[@]}" exec -T postgres psql -U automaton -d automaton -Atc 'select 1' >/dev/null 2>&1 && break
    sleep 2
done
"${compose[@]}" exec -T postgres psql -U automaton -d automaton -v ON_ERROR_STOP=1 -q \
    -c 'create table users(id int primary key, name text); create table apps(id int primary key); create table "__History"(id int primary key); create table "AspNetRoles"(id int primary key); insert into users select g, g::text from generate_series(1,50) g; insert into apps select g from generate_series(1,5) g' < /dev/null

make_backup() { # <name>
    local dir=$backups/$1
    mkdir -p "$dir/app-data"
    "${compose[@]}" exec -T postgres pg_dump -U automaton -d automaton --format=custom < /dev/null > "$dir/database.dump"
    "${compose[@]}" exec -T postgres pg_restore --data-only -f - < "$dir/database.dump" | awk '/^COPY /{n=$2;gsub(/"/,"",n);sub(/^public\./,"",n);r[n]=0;c=n;next}/^\\\.$/{c="";next}c!=""{r[c]++}END{for(t in r)print t,r[t]}' | LC_ALL=C sort > "$dir/table-counts.txt"
    mkdir "$work/a"; head -c 20000 /dev/urandom > "$work/a/file"
    tar -C "$work/a" -czf "$dir/app-data/1.tar.gz" .; rm -rf "$work/a"
    printf 'web\tapp-one\tvol\tworkspace/data/app-one\t1.tar.gz\n' > "$dir/app-data/manifest.tsv"
    (cd "$dir" && sha256sum database.dump table-counts.txt app-data/1.tar.gz app-data/manifest.tsv > SHA256SUMS)
}
make_backup automaton-20261201T030000Z
make_backup automaton-20261202T030000Z

export AUTOMATON_BACKUP_LOCK_FILE=$work/backup.lock AUTOMATON_RESTORE_CHECK_LOCK_FILE=$work/check.lock AUTOMATON_BACKUP_REQUEST_DIR=$work/requests AUTOMATON_RESTORE_CHECK_LOCK_WAIT=1 AUTOMATON_LOCK_FILE=$work/install.lock
run_check() { bash "$install/restore-check.sh" --install-dir "$install"; }
state() { python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["restoreCheck"][sys.argv[2]])' "$config/status/backup.json" "$1"; }
nothing_left() {
    [[ -z $(docker ps -aq --filter label=automaton.resource=restore-check) ]] || fail "$1: a throwaway container is left"
    [[ -z $(docker volume ls -q --filter label=automaton.resource=restore-check) ]] || fail "$1: a throwaway volume is left"
}

run_check >/dev/null || fail 'a good backup must pass'
[[ $(state state) == proven && $(state tables) == 4 && $(state apps) == 1 ]] || fail "a good backup must be proven with its counts, got $(state state) $(state tables) $(state apps)"
nothing_left good

cp "$backups/automaton-20261202T030000Z/database.dump" "$work/good.dump"
head -c 300 /dev/urandom | dd of="$backups/automaton-20261202T030000Z/database.dump" bs=1 seek=200 conv=notrunc 2>/dev/null
if run_check >/dev/null 2>&1; then fail 'a corrupted database.dump must fail'; fi
[[ $(state state) == failed ]] || fail 'a corrupted backup must show failed in backup.json'
nothing_left corrupted
cp "$work/good.dump" "$backups/automaton-20261202T030000Z/database.dump"

archive=$backups/automaton-20261202T030000Z/app-data/1.tar.gz
cp "$archive" "$work/good.tar.gz"
head -c 10000 "$work/good.tar.gz" > "$archive"
(cd "$backups/automaton-20261202T030000Z" && sha256sum database.dump table-counts.txt app-data/1.tar.gz app-data/manifest.tsv > SHA256SUMS)
if run_check >/dev/null 2>&1; then fail 'a truncated app-data archive must fail'; fi
[[ $(state state) == failed ]] || fail 'a truncated archive must show failed'
nothing_left truncated
cp "$work/good.tar.gz" "$archive"
(cd "$backups/automaton-20261202T030000Z" && sha256sum database.dump table-counts.txt app-data/1.tar.gz app-data/manifest.tsv > SHA256SUMS)

# Rows added to the live database after the backup never fail the check; a restore with fewer rows than the backup holds does.
"${compose[@]}" exec -T postgres psql -U automaton -d automaton -q -c 'insert into users select g, g::text from generate_series(100,400) g' < /dev/null
run_check >/dev/null || fail 'growth of the live database after the backup must not fail the check'
sed -i 's/^users 50$/users 80/' "$backups/automaton-20261202T030000Z/table-counts.txt"
(cd "$backups/automaton-20261202T030000Z" && sha256sum database.dump table-counts.txt app-data/1.tar.gz app-data/manifest.tsv > SHA256SUMS)
if run_check >/dev/null 2>&1; then fail 'a restore with fewer rows than the backup must fail'; fi
[[ $(state state) == failed ]] || fail 'fewer restored rows must show failed'
sed -i 's/^users 80$/users 50/' "$backups/automaton-20261202T030000Z/table-counts.txt"
(cd "$backups/automaton-20261202T030000Z" && sha256sum database.dump table-counts.txt app-data/1.tar.gz app-data/manifest.tsv > SHA256SUMS)
rm "$backups/automaton-20261202T030000Z/table-counts.txt"
(cd "$backups/automaton-20261202T030000Z" && sha256sum database.dump app-data/1.tar.gz app-data/manifest.tsv > SHA256SUMS)
run_check >/dev/null || fail 'a backup without a manifest must still pass'
[[ $(state state) == proven ]] || fail 'a backup without a manifest must be proven'

# A backup that holds no app-data (0.2.236 or later) is checked without a traceback and claims nothing about apps.
nodata=$backups/automaton-20261203T030000Z
mkdir "$nodata"
cp "$backups/automaton-20261201T030000Z/database.dump" "$backups/automaton-20261201T030000Z/table-counts.txt" "$nodata/"
(cd "$nodata" && sha256sum database.dump table-counts.txt > SHA256SUMS)
run_check >"$work/nodata.out" 2>&1 || fail 'a backup without app-data must pass'
! grep -q Traceback "$work/nodata.out" || fail 'a backup without app-data must not print a traceback'
[[ $(state state) == proven && $(state apps) == None ]] || fail 'a backup without app-data must be proven and claim no apps'
rm -rf "$nodata"

# Two requests at once run one check.
before=$(python3 -c 'import json,sys; print(len(json.load(open(sys.argv[1]))["restoreCheck"]["history"]))' "$config/status/backup.json")
run_check >/dev/null 2>&1 & first=$!
run_check >/dev/null 2>&1 & second=$!
wait "$first" "$second" || true
after=$(python3 -c 'import json,sys; print(len(json.load(open(sys.argv[1]))["restoreCheck"]["history"]))' "$config/status/backup.json")
((after == before + 1)) || fail "two requests at once must run one check, history grew by $((after - before))"
nothing_left concurrent

# A backup running makes the check skip, not fail.
exec 8>"$work/backup.lock"; flock 8
run_check >/dev/null
[[ $(state state) == skipped ]] || fail 'a running backup must make the check skip'
exec 8>&-

# The history keeps at most 90 results, newest first.
python3 - "$config/status/backup.json" <<'PY'
import json, sys
s = json.load(open(sys.argv[1]))
s['restoreCheck']['history'] = [{'state': 'proven', 'checkedAt': 'old'}] * 95
json.dump(s, open(sys.argv[1], 'w'))
PY
run_check >/dev/null
count=$(python3 -c 'import json,sys; print(len(json.load(open(sys.argv[1]))["restoreCheck"]["history"]))' "$config/status/backup.json")
[[ $count == 90 ]] || fail "the history must keep 90 results, has $count"
[[ $(state state) == proven ]] || fail 'the newest result must come first'

# With the setting off nothing runs.
printf 'check=off\nschedule=weekly\n' > "$config/restore-check-settings"
docker() { fail 'docker must not run when the check is off'; }
export -f docker
run_check >/dev/null
unset -f docker
[[ $(state state) == off ]] || fail 'the setting off must show off in backup.json'

# Switching the check back on must show on, with the new schedule, in backup.json.
status_dir=$config/status schedule=daily
systemctl() { echo 'Mon 2030-01-07 03:00:00 UTC'; }
eval "$(sed -n '/^record_settings() {/,/^}/p' "$repo/docker/install/restore-check.sh")"
record_settings
[[ $(state enabled) == True && $(state schedule) == daily && $(state state) == pending ]] || fail 'switching on must update backup.json'
echo PASS
