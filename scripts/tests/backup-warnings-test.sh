#!/usr/bin/env bash
# backup_warnings against real Docker volumes (needs a Docker daemon). Creates e2e-test-* resources and removes them.
#   scripts/tests/backup-warnings-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
tag=e2e-test-w$$
covered=${tag}_data
uncovered=${tag}_extra
helper=alpine
cleanup() {
    docker rm -f "$tag-plain" "$tag-extra" "$tag-web" "$tag-srv" >/dev/null 2>&1 || true
    docker volume rm -f "$covered" "$uncovered" "${tag}_ws" >/dev/null 2>&1 || true
    rm -rf -- "$work"
}
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
# Only the fixtures: wrap docker so container listings are limited to this test's containers.
mkdir "$work/bin"
cat > "$work/bin/docker" <<WRAP
#!/usr/bin/env bash
if [[ "\$1" == "ps" ]]; then exec $(command -v docker) ps --filter name=$tag "\${@:2}"; fi
exec $(command -v docker) "\$@"
WRAP
chmod +x "$work/bin/docker"
export PATH="$work/bin:$PATH"
source <(sed -n '/^# warnings:begin/,/^# warnings:end/p' "$repo/docker/install/backup.sh")

docker volume create --label com.docker.compose.project="${tag}-plain" --label com.docker.compose.volume=data "$covered" >/dev/null
docker volume create "$uncovered" >/dev/null
docker run --rm -v "$covered:/v" -v "$uncovered:/u" "$helper" sh -c 'echo a > /v/a; echo b > /u/b'
docker run -d --name "$tag-plain" --label com.docker.compose.project="${tag}-plain" -v "$covered:/data" "$helper" sleep 600 >/dev/null
docker run -d --name "$tag-extra" --label com.docker.compose.project="${tag}-extra" -v "$uncovered:/extra" "$helper" sleep 600 >/dev/null
docker exec "$tag-plain" sh -c 'echo t > /tmp/x'

webvol=${tag}_ws; webapp=11111111-1111-1111-1111-111111111111
docker volume create "$webvol" >/dev/null
docker run --rm -v "$webvol:/v" "$helper" sh -c "mkdir -p /v/workspace/data/$webapp && echo w > /v/workspace/data/$webapp/f"
webmp=$(docker volume inspect --format '{{.Mountpoint}}' "$webvol")
docker run -d --name "$tag-web" --label com.automaton.app-id=$webapp -v "$webmp/workspace/data/$webapp:/automaton/data" "$helper" sleep 600 >/dev/null

make_backup() { # <dir> <app data bytes>
    mkdir -p "$1/app-data"
    head -c "$2" /dev/zero > "$1/app-data/1.tar.gz"
    printf 'compose\t%s\t%s\tdata\t1.tar.gz\n' "${tag}-plain" "$covered" > "$1/app-data/manifest.tsv"
    printf 'web\t%s\t%s\tworkspace/data/%s\t1.tar.gz\n' "$webapp" "$webvol" "$webapp" >> "$1/app-data/manifest.tsv"
    head -c 1000 /dev/zero > "$1/database.dump"
}
make_backup "$work/first" 1000
backup_warnings "$work/first" "$helper" automaton-server-test ''
grep -q "${tag}-extra.*/extra" "$work/first/warnings.txt" || fail "no warning for the uncovered volume: $(cat "$work/first/warnings.txt")"
grep -q "$webapp" "$work/first/warnings.txt" && fail "web app with a bind-mounted data folder got a warning: $(cat "$work/first/warnings.txt")"
grep -q "${tag}-plain" "$work/first/warnings.txt" && fail "app with only its data folder got a warning: $(cat "$work/first/warnings.txt")"

[[ $(grep -c "${tag}-extra.*/extra" "$work/first/warnings.txt") == 1 ]] || fail "uncovered folder listed more than once: $(cat "$work/first/warnings.txt")"
srv=$tag-srv
docker run -d --name "$srv" --label com.docker.compose.project=automaton-server-test "$helper" sleep 600 >/dev/null
docker exec "$srv" sh -c 'echo t > /root/x'
backup_warnings "$work/first" "$helper" automaton-server-test ''
grep -q "automaton-server-test" "$work/first/warnings.txt" && fail "the server's own service was reported: $(cat "$work/first/warnings.txt")"
docker rm -f "$srv" >/dev/null

make_backup "$work/second" 100
head -c 100 /dev/zero > "$work/second/database.dump"
backup_warnings "$work/second" "$helper" automaton-server-test "$work/first"
grep -q "${tag}-plain.*shrank" "$work/second/warnings.txt" || fail "no shrink warning: $(cat "$work/second/warnings.txt")"
grep -q 'database dump shrank' "$work/second/warnings.txt" || fail 'no database shrink warning'
echo PASS
