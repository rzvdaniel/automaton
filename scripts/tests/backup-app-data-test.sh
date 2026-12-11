#!/usr/bin/env bash
# Restoring an app-data backup made before restic (backup.sh no longer writes them) with restore.sh against real Docker volumes (needs a Docker daemon;
# runs as any user in the docker group). Creates volumes named e2e-test-*, never touches other volumes, removes its own.
#   scripts/tests/backup-app-data-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
tag=e2e-test-$$
web_volume=$tag-workspace
compose_volume=${tag}_uploads
other_volume=${tag}-other-workspace
app=11111111-2222-3333-4444-555555555555
other_app=66666666-7777-8888-9999-aaaaaaaaaaaa
helper=alpine
cleanup() {
    docker rm -f "$tag-web" "$tag-compose" >/dev/null 2>&1 || true
    docker volume rm -f "$web_volume" "$compose_volume" "$other_volume" "$tag-renamed-workspace" "$tag-remote-ws" >/dev/null 2>&1 || true
    rm -rf -- "$work"
}
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

# Only the fixtures: wrap docker so volume listings are limited to this test's volumes.
mkdir "$work/bin"
cat > "$work/bin/docker" <<WRAP
#!/usr/bin/env bash
if [[ "\$1 \$2" == "volume ls" ]]; then exec $(command -v docker) volume ls --filter name=$tag "\${@:3}"; fi
exec $(command -v docker) "\$@"
WRAP
chmod +x "$work/bin/docker"
export PATH="$work/bin:$PATH"

extract() { sed -n '/^# app-data:begin/,/^# app-data:end/p' "$1"; }
source <(extract "$repo/docker/install/restore.sh")

docker volume create --label automaton.resource=machine-workspace-volume "$web_volume" >/dev/null
docker volume create --label automaton.resource=machine-workspace-volume "$other_volume" >/dev/null
docker volume create --label com.docker.compose.project="$tag" --label com.docker.compose.volume=uploads "$compose_volume" >/dev/null
docker run --rm -v "$web_volume:/v" "$helper" sh -c "mkdir -p /v/workspace/data/$app/data/sub /v/workspace/data/$other_app/data /v/workspace/data/not-a-guid && echo web-one > /v/workspace/data/$app/data/a.txt && echo web-nested > /v/workspace/data/$app/data/sub/b.txt && echo other > /v/workspace/data/$other_app/data/o.txt"
docker run --rm -v "$compose_volume:/v" "$helper" sh -c 'echo compose-file > /v/upload.pdf'
docker run -d --name "$tag-web" --label "com.automaton.app-id=$app" "$helper" sleep 600 >/dev/null
docker run -d --name "$tag-compose" --label "com.docker.compose.project=$tag" "$helper" sleep 600 >/dev/null

# A backup in the old layout, built by hand: backup.sh no longer creates app-data archives.
mkdir -p "$work/backup/app-data"
manifest="$work/backup/app-data/manifest.tsv"
n=0
archive() { n=$((n + 1)); docker run --rm --user 0:0 --entrypoint sh -v "$1:/v:ro" "$helper" -c "tar -C /v/$2 -cf - ." | gzip > "$work/backup/app-data/$n.tar.gz"; }
archive "$web_volume" "workspace/data/$app"; printf 'web\t%s\t%s\tworkspace/data/%s\t%s.tar.gz\n' "$app" "$web_volume" "$app" "$n" >> "$manifest"
archive "$web_volume" "workspace/data/$other_app"; printf 'web\t%s\t%s\tworkspace/data/%s\t%s.tar.gz\n' "$other_app" "$web_volume" "$other_app" "$n" >> "$manifest"
archive "$compose_volume" .; printf 'compose\t%s\t%s\tuploads\t%s.tar.gz\n' "$tag" "$compose_volume" "$n" >> "$manifest"

# Wipe everything, then a full restore (the compose volume is deleted entirely).
docker run --rm -v "$web_volume:/v" "$helper" sh -c 'rm -rf /v/workspace/data/*'
docker rm -f "$tag-compose" >/dev/null
docker volume rm "$compose_volume" >/dev/null
restore_app_data '' "$helper" "$work/backup" >/dev/null
check() { [[ $(docker run --rm -v "$1:/v:ro" "$helper" cat "/v/$2") == "$3" ]] || fail "$2 in $1 is not '$3'"; }
check "$web_volume" "workspace/data/$app/data/a.txt" web-one
check "$web_volume" "workspace/data/$app/data/sub/b.txt" web-nested
check "$web_volume" "workspace/data/$other_app/data/o.txt" other
check "$compose_volume" upload.pdf compose-file
[[ $(docker volume inspect -f '{{index .Labels "com.docker.compose.volume"}}' "$compose_volume") == uploads ]] || fail 'compose volume lost its label'
[[ $(docker inspect -f '{{.State.Running}}' "$tag-web") == true ]] || fail 'the app container was not started again'

# Single-app restore: changes only the chosen app.
docker run --rm -v "$web_volume:/v" "$helper" sh -c "rm -rf /v/workspace/data/$app/data/* && echo changed > /v/workspace/data/$other_app/data/o.txt"
restore_app_data "$app" "$helper" "$work/backup" >/dev/null
check "$web_volume" "workspace/data/$app/data/a.txt" web-one
check "$web_volume" "workspace/data/$other_app/data/o.txt" changed
restore_app_data nobody "$helper" "$work/backup" >/dev/null 2>&1 && fail 'an unknown app was accepted'
# A fresh server: the manifest names a volume that is gone. With one Runner volume the data lands there; with none it is skipped.
renamed_volume=$tag-renamed-workspace
docker volume create --label automaton.resource=machine-workspace-volume "$renamed_volume" >/dev/null
docker volume rm "$web_volume" "$other_volume" >/dev/null
restore_app_data '' "$helper" "$work/backup" >/dev/null
check "$renamed_volume" "workspace/data/$app/data/a.txt" web-one
check "$renamed_volume" "workspace/data/$other_app/data/o.txt" other
docker volume rm "$renamed_volume" >/dev/null
restore_app_data '' "$helper" "$work/backup" 2>"$work/err" >/dev/null || true
grep -q 'install the Runner first' "$work/err" || fail 'a restore with no Runner volume did not say to install the Runner'
# An empty backup (a host with no apps) restores cleanly; a tampered manifest is refused.
mkdir -p "$work/empty/app-data" "$work/bad/app-data"
: > "$work/empty/app-data/manifest.tsv"
restore_app_data '' "$helper" "$work/empty" || fail 'a full restore of a backup without apps failed'
printf 'web\t%s\t/etc\t.\t1.tar.gz\n' "$app" > "$work/bad/app-data/manifest.tsv"
restore_app_data '' "$helper" "$work/bad" >/dev/null 2>&1 && fail 'a manifest with a host path was accepted'
# Apps on a Runner of another machine are listed and named in the warnings; apps on a local Runner are not.
source <(sed -n '/^# remote-apps:begin/,/^# remote-apps:end/p' "$repo/docker/install/backup.sh")
mkdir "$work/remote"
docker volume create --label automaton.resource=machine-workspace-volume --label automaton.installation-id=local-install "$tag-remote-ws" >/dev/null
compose=(fake_compose)
fake_compose() { printf '%s\t%s\t%s\n' 11111111-2222-3333-4444-555555555555 Blog box-2; }
remote_apps "$work/remote" > "$work/remote/out.txt"
grep -q "App Blog runs on another machine (Runner box-2)" "$work/remote/warnings.txt" || fail 'a remote app was not named in the warnings'
[[ $(cut -f2 "$work/remote/remote-apps.tsv") == Blog ]] || fail 'a remote app was not listed'
fake_compose() { return 0; }
remote_apps "$work/remote" > /dev/null
[[ ! -s "$work/remote/remote-apps.tsv" ]] || fail 'a server with only local apps listed a remote app'
fake_compose() { printf '%s\n' "${@: -1}" > "$work/remote/query.sql"; printf '%s\t%s\t%s\n' 11111111-2222-3333-4444-555555555555 Blog box-2; }
remote_apps "$work/remote" > /dev/null
grep -q "NOT IN (.*'local-install'" "$work/remote/query.sql" || fail 'a local Runner was not excluded'
(docker() { :; }; remote_apps "$work/remote" > /dev/null)
[[ $(cut -f2 "$work/remote/remote-apps.tsv") == Blog ]] || fail 'a host without a Runner volume listed no remote app'
grep -q 'NOT IN' "$work/remote/query.sql" && fail 'a host without a Runner volume excluded a Runner'
(docker() { return 1; }; remote_apps "$work/remote" > /dev/null)
[[ ! -s "$work/remote/remote-apps.tsv" ]] || fail 'apps were listed although Docker could not be asked'
echo PASS
