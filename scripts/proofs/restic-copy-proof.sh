#!/usr/bin/env bash
# Proof for #2428: the bucket snapshot is the local snapshot (restic copy), even when the app's files change in between.
# Usage: restic-copy-proof.sh [env-file]   (default ~/.config/automaton-test/r2.env; test bucket only)
set -uo pipefail

IMAGE=docker.io/restic/restic:0.18.1@sha256:39d9072fb5651c80d75c7a811612eb60b4c06b32ffe87c2e9f3c7222e1797e76
AWSCLI_IMAGE=amazon/aws-cli:2.17.0
ENV_FILE=${1:-$HOME/.config/automaton-test/r2.env}
RUN=e2e-copy-$(date +%s)
PREFIX=proof-$RUN
VOL=$RUN-data
APP=$RUN-app
PASSWORD=$(head -c 24 /dev/urandom | base64 | tr -d '/+=')
WORK=$(mktemp -d)

get() { grep -m1 "^$1=" "$ENV_FILE" | cut -d= -f2- | tr -d '\r'; }
R2_ENDPOINT=$(get R2_ENDPOINT); R2_BUCKET=$(get R2_BUCKET)
R2_ACCESS_KEY_ID=$(get R2_ACCESS_KEY_ID); R2_SECRET_ACCESS_KEY=$(get R2_SECRET_ACCESS_KEY)
for v in R2_ENDPOINT R2_BUCKET R2_ACCESS_KEY_ID R2_SECRET_ACCESS_KEY; do
  [ -n "${!v}" ] || { echo "missing $v in $ENV_FILE"; exit 2; }
done
R2_ENDPOINT=${R2_ENDPOINT%/}
case $R2_ENDPOINT in https://*) ;; *) R2_ENDPOINT=https://$R2_ENDPOINT ;; esac
BUCKET_REPO=s3:$R2_ENDPOINT/$R2_BUCKET/$PREFIX
cat >"$WORK/env" <<ENVEOF
AWS_ACCESS_KEY_ID=$R2_ACCESS_KEY_ID
AWS_SECRET_ACCESS_KEY=$R2_SECRET_ACCESS_KEY
AWS_DEFAULT_REGION=auto
RESTIC_PASSWORD=$PASSWORD
RESTIC_FROM_PASSWORD=$PASSWORD
ENVEOF
chmod 600 "$WORK/env"
LOCAL=$WORK/local
mkdir -p "$LOCAL"

fail=0
check() { if [ "$2" = ok ]; then echo "PASS: $1"; else echo "FAIL: $1"; fail=1; fi; }
restic() { docker run --rm --env-file "$WORK/env" -v "$LOCAL":/repository "$@"; }

cleanup() {
  echo "== cleanup"
  docker rm -f "$APP" >/dev/null 2>&1
  docker volume rm "$VOL" >/dev/null 2>&1
  docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3 rm --recursive "s3://$R2_BUCKET/$PREFIX/" --endpoint-url "$R2_ENDPOINT" >/dev/null 2>&1
  echo "objects left under $PREFIX:"
  docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3 ls --recursive "s3://$R2_BUCKET/$PREFIX/" --endpoint-url "$R2_ENDPOINT" 2>&1 | wc -l
  docker run --rm -v "$WORK":/w alpine:3.20 rm -rf /w/local >/dev/null 2>&1
  rm -rf "$WORK"
}
trap cleanup EXIT

echo "== restic image $IMAGE"
docker volume create "$VOL" >/dev/null
docker run -d --name "$APP" -v "$VOL":/data alpine:3.20 sh -c 'sleep 3600' >/dev/null
docker exec "$APP" sh -c 'mkdir -p /data/sub; head -c 2000000 /dev/urandom >/data/big.bin; echo before >/data/sub/a.txt'

restic "$IMAGE" -r /repository init >/dev/null 2>&1 && check "local repository init" ok || check "local repository init" no
docker pause "$APP" >/dev/null
restic -v "$VOL":/source/volumes/data:ro "$IMAGE" -r /repository backup --json --tag app-proof /source/volumes/data >"$WORK/backup.json" 2>&1 \
  && check "local backup while the app is paused" ok || check "local backup" no
docker unpause "$APP" >/dev/null
LOCAL_SNAPSHOT=$(grep -o '"snapshot_id":"[0-9a-f]*"' "$WORK/backup.json" | head -1 | cut -d'"' -f4)
LOCAL_SNAPSHOT=$(restic "$IMAGE" -r /repository snapshots --json 2>/dev/null | grep -o '"id":"[0-9a-f]*"' | head -1 | cut -d'"' -f4)
echo "local snapshot: ${LOCAL_SNAPSHOT:0:8}"

docker exec "$APP" sh -c 'echo after >/data/sub/a.txt; echo more >/data/sub/b.txt'

restic "$IMAGE" -r "$BUCKET_REPO" init --copy-chunker-params --from-repo /repository >/dev/null 2>&1 \
  && check "bucket init with the local chunker parameters" ok || check "bucket init" no
restic "$IMAGE" -r "$BUCKET_REPO" copy --from-repo /repository --tag app-proof >/dev/null 2>&1 \
  && check "restic copy to the bucket (no app volume mounted)" ok || check "restic copy" no

BUCKET_JSON=$(restic "$IMAGE" -r "$BUCKET_REPO" snapshots --json 2>/dev/null)
BUCKET_SNAPSHOT=$(echo "$BUCKET_JSON" | grep -o '"id":"[0-9a-f]*"' | head -1 | cut -d'"' -f4)
BUCKET_ORIGINAL=$(echo "$BUCKET_JSON" | grep -o '"original":"[0-9a-f]*"' | head -1 | cut -d'"' -f4)
echo "bucket snapshot: ${BUCKET_SNAPSHOT:0:8}"
[ -n "$LOCAL_SNAPSHOT" ] && [ "$BUCKET_ORIGINAL" = "$LOCAL_SNAPSHOT" ] && check "bucket snapshot is the copy of the local snapshot (original id matches)" ok || check "bucket snapshot is the copy of the local snapshot" no

restic "$IMAGE" -r "$BUCKET_REPO" dump "$BUCKET_SNAPSHOT" /source/volumes/data/sub/a.txt 2>/dev/null | grep -qx before \
  && check "bucket holds the file as it was when the app paused ('before', not 'after')" ok || check "bucket content is the paused state" no
restic "$IMAGE" -r "$BUCKET_REPO" ls "$BUCKET_SNAPSHOT" 2>/dev/null | grep -q 'sub/b.txt' \
  && check "file created after the pause is not in the bucket snapshot" no || check "file created after the pause is not in the bucket snapshot" ok

exit $fail
