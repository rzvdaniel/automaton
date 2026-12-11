#!/usr/bin/env bash
set -uo pipefail

IMAGE=docker.io/restic/restic:0.18.1@sha256:39d9072fb5651c80d75c7a811612eb60b4c06b32ffe87c2e9f3c7222e1797e76
RUN=e2e-restore-$(date +%s)
VOL=$RUN-data
OTHER=$RUN-other
PASSWORD=$(head -c 24 /dev/urandom | base64 | tr -d '/+=')
NEWPASSWORD=$(head -c 24 /dev/urandom | base64 | tr -d '/+=')
WORK=$(mktemp -d)
printf 'RESTIC_PASSWORD=%s\nRESTIC_FROM_PASSWORD=%s\n' "$NEWPASSWORD" "$PASSWORD" >"$WORK/pull.env"
printf 'RESTIC_PASSWORD=%s\n' "$PASSWORD" >"$WORK/old.env"
printf 'RESTIC_PASSWORD=%s\n' "$NEWPASSWORD" >"$WORK/new.env"
mkdir -p "$WORK/old" "$WORK/new"

fail=0
check() { if [ "$2" = ok ]; then echo "PASS: $1"; else echo "FAIL: $1"; fail=1; fi; }
restic() { local env=$1; shift; docker run --rm --network none --env-file "$WORK/$env.env" "$@"; }

cleanup() {
  docker volume rm "$VOL" "$OTHER" >/dev/null 2>&1
  docker run --rm -v "$WORK":/w alpine:3.20 rm -rf /w/old /w/new >/dev/null 2>&1
  rm -rf "$WORK"
}
trap cleanup EXIT

docker volume create "$VOL" >/dev/null
docker volume create "$OTHER" >/dev/null
docker run --rm -v "$VOL":/data -v "$OTHER":/other alpine:3.20 sh -c 'mkdir -p /data/sub; echo before >/data/sub/a.txt; echo keep >/other/k.txt'

restic old -v "$WORK/old":/repository "$IMAGE" -r /repository init >/dev/null 2>&1
restic old -v "$WORK/old":/repository -v "$VOL":/source/volumes/data:ro "$IMAGE" -r /repository backup --json --tag app-proof /source/volumes/data >/dev/null 2>&1 \
  && check "backup of the volume" ok || check "backup of the volume" no

docker run --rm -v "$VOL":/data alpine:3.20 sh -c 'echo after >/data/sub/a.txt; echo mistake >/data/sub/extra.txt'

docker run --rm --env-file "$WORK/pull.env" -v "$WORK/old":/old -v "$WORK/new":/repository "$IMAGE" -r /repository init --copy-chunker-params --from-repo /old </dev/null
docker run --rm --env-file "$WORK/pull.env" -v "$WORK/old":/old -v "$WORK/new":/repository "$IMAGE" -r /repository copy --from-repo /old --tag app-proof latest >/dev/null 2>&1 \
  && check "latest snapshot copied into a repository with a different password (fresh machine)" ok || check "copy into the fresh repository" no

restic new -v "$WORK/new":/repository -v "$VOL":/source/volumes/data -v "$OTHER":/source/volumes/other "$IMAGE" -r /repository restore latest --tag app-proof --target / --delete --include /source/volumes/data >/dev/null 2>&1 \
  && check "restore into the mounted volume" ok || check "restore into the mounted volume" no

[ "$(docker run --rm -v "$VOL":/data alpine:3.20 cat /data/sub/a.txt)" = before ] && check "a script reads the old content" ok || check "a script reads the old content" no
docker run --rm -v "$VOL":/data alpine:3.20 test -e /data/sub/extra.txt \
  && check "file added after the backup is removed" no || check "file added after the backup is removed" ok
[ "$(docker run --rm -v "$OTHER":/o alpine:3.20 cat /o/k.txt)" = keep ] && check "a volume that was not restored is untouched" ok || check "other volume untouched" no
exit $fail
