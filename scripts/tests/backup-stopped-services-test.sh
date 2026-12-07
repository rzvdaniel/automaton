#!/usr/bin/env bash
# A safety backup finds the API and Worker containers when they are stopped, and says what is missing when one is gone.
# Runs against a fake docker; touches only a temp directory.
#   scripts/tests/backup-stopped-services-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

mkdir "$work/bin"
cat > "$work/bin/docker" <<'WRAP'
#!/usr/bin/env bash
case "$*" in
  "inspect "*) echo automaton ;;
  "ps -aq "*) [[ -z ${FAKE_NO_WORKER:-} ]] || exit 0
     case "$*" in *service=worker*) echo workercontainer ;; esac ;;
  "compose ps -aq api") echo apicontainer ;;
  "compose exec -T postgres pg_restore --data-only"*) cat > /dev/null; printf 'COPY public.apps (id) FROM stdin;\n1\n\\.\n' ;;
  "compose exec "*) cat > /dev/null; echo fake-dump ;;
  "cp "*) tar -cf - -C "$FAKE_KEYS" . ;;
esac
WRAP
chmod +x "$work/bin/docker"
export PATH="$work/bin:$PATH"
mkdir "$work/keys"; echo key > "$work/keys/key.xml"; export FAKE_KEYS=$work/keys

source <(sed -n '/^stopped_or_running_worker() {/,/^}/p;/^take_backup() {/,/^}/p' "$repo/docker/install/backup.sh")
compose=(docker compose); install_dir=$work/install; backup_root=$install_dir/backups/nightly; age_image=
name_pattern='^automaton-'; keep=7; safety=''; max_safety_backups=3
backup_app_data() { mkdir "$1/app-data"; }
list_backups() { :; }
mkdir -p "$install_dir"
take_backup >/dev/null 2>&1 || fail 'a backup with the API and Worker stopped failed'
saved=$(echo "$backup_root"/automaton-*)
for archive in api-keys worker-keys; do
  tar -tzf "$saved/$archive.tar.gz" | grep -q key.xml || fail "$archive is missing from the backup"
done
missing=$(FAKE_NO_WORKER=1 take_backup 2>&1 || true); echo "$missing" >&2
grep -q "Worker container is missing" <<<"$missing" || fail "a missing worker was not reported"
echo 'backup-stopped-services-test: ok'
