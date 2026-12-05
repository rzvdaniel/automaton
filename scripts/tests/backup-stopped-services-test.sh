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
esac
WRAP
chmod +x "$work/bin/docker"
export PATH="$work/bin:$PATH"

source <(sed -n '/^stopped_or_running_worker() {/,/^}/p' "$repo/docker/install/backup.sh")
[[ $(stopped_or_running_worker apicontainer) == workercontainer ]] || fail 'a stopped worker was not found'
[[ -z $(FAKE_NO_WORKER=1 stopped_or_running_worker apicontainer) ]] || fail 'a missing worker was reported found'
grep -q 'ps -aq api' "$repo/docker/install/backup.sh" || fail 'the API lookup skips stopped containers'
! grep -q 'compose[@]}" ps -q ' "$repo/docker/install/backup.sh" || fail 'a compose lookup still skips stopped containers'
echo 'backup-stopped-services-test: ok'
