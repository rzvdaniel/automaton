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
  "compose --profile * config "*) echo '{"name": "automaton-server", "services": {"api": {}}}' ;;
  "ps -a "*service=worker*) echo 'appcontainer automaton-app-1'; [[ -n ${FAKE_NO_WORKER:-} ]] || echo 'workercontainer automaton-server-worker-1' ;;
  "ps -a "*service=api*) printf '%s\n' 'appcontainer automaton-app-1' 'apicontainer automaton-server-api-2' 'secondcontainer automaton-server-api-3' ;;
  "cp appcontainer"*) exit 1 ;;
  "compose exec -T postgres pg_restore --data-only"*) cat > /dev/null; printf 'COPY public.apps (id) FROM stdin;\n1\n\\.\n' ;;
  "compose exec "*) cat > /dev/null; echo fake-dump ;;
  "cp "*) tar -cf - -C "$FAKE_KEYS" . ;;
esac
WRAP
chmod +x "$work/bin/docker"
export PATH="$work/bin:$PATH"
mkdir "$work/keys"; echo key > "$work/keys/key.xml"; export FAKE_KEYS=$work/keys

source <(sed -n '/^server_container() {/,/^}/p;/^take_backup() {/,/^}/p' "$repo/docker/install/backup.sh")
compose=(docker compose); install_dir=$work/install; backup_root=$install_dir/backups/nightly; age_image=
name_pattern='^automaton-'; keep=7; safety=''; max_safety_backups=3
list_backups() { :; }
mkdir -p "$install_dir"
take_backup >/dev/null 2>&1 || fail 'a backup with the API and Worker stopped failed'
saved=$(echo "$backup_root"/automaton-*)
for archive in api-keys worker-keys; do
  tar -tzf "$saved/$archive.tar.gz" | grep -q key.xml || fail "$archive is missing from the backup"
done
missing=$(FAKE_NO_WORKER=1 take_backup 2>&1 || true); echo "$missing" >&2
grep -q "Worker container is missing" <<<"$missing" || fail "a missing worker was not reported"
fixed=$(docker() { case "$*" in *config*) echo '{"name": "x", "services": {"api": {"container_name": "my-api"}}}' ;; *) printf '%s\n' 'a automaton-app-1' 'b my-api' ;; esac; }; server_container api)
[[ "$fixed" == b ]] || fail "a fixed container name was not used: $fixed"
for script in docker/install/restore.sh scripts/update-automaton.sh; do
  [[ "$(sed -n '/^server_container() {/,/^}/p' "$repo/$script" | sed 's/old_compose/compose/')" == "$(sed -n '/^server_container() {/,/^}/p' "$repo/docker/install/backup.sh" | grep -v '^ *#')" ]] || fail "$script chooses containers differently"
done
echo 'backup-stopped-services-test: ok'
