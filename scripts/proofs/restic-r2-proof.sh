#!/usr/bin/env bash
# Proof for #2407: back up a Docker volume to an R2 test bucket with restic and restore it in a fresh container.
# Usage: restic-r2-proof.sh [--lock | --lock-cleanup] [env-file]   (default ~/.config/automaton-test/r2.env; test bucket only)
#   --lock          #2423: with a bucket lock on locktest/{data,index,snapshots}/, back up twice, restore, try to delete a
#                   new snapshot and run forget --prune; the locktest/ repository stays in place
#   --lock-cleanup  run a day later: forget --prune --keep-last 1, check the kept snapshot restores, then remove the
#                   locktest/ repository once the lock has expired
set -uo pipefail

RESTIC_IMAGE=restic/restic:0.20.0
AWSCLI_IMAGE=amazon/aws-cli:2.17.0
MODE=basic
case ${1:-} in --lock) MODE=lock; shift ;; --lock-cleanup) MODE=lock-cleanup; shift ;; esac
ENV_FILE=${1:-$HOME/.config/automaton-test/r2.env}
RUN=e2e-restic-$(date +%s)
PREFIX=proof-$RUN
PASS_FILE=$(dirname "$ENV_FILE")/locktest.pass
if [ "$MODE" != basic ]; then
  PREFIX=locktest
  if [ -s "$PASS_FILE" ]; then PASSWORD=$(cat "$PASS_FILE")
  elif [ "$MODE" = lock ]; then
    PASSWORD=$(head -c 24 /dev/urandom | base64 | tr -d '/+=')
    (umask 077; printf %s "$PASSWORD" >"$PASS_FILE")
  else echo "no $PASS_FILE: nothing to clean up"; exit 2; fi
fi
VOL=$RUN-data
RESTORE_VOL=$RUN-restore
APP=$RUN-app
[ -n "${PASSWORD:-}" ] || PASSWORD=$(head -c 24 /dev/urandom | base64 | tr -d '/+=')
WORK=$(mktemp -d)

get() { grep -m1 "^$1=" "$ENV_FILE" | cut -d= -f2- | tr -d '\r'; }
R2_ENDPOINT=$(get R2_ENDPOINT); R2_BUCKET=$(get R2_BUCKET)
R2_ACCESS_KEY_ID=$(get R2_ACCESS_KEY_ID); R2_SECRET_ACCESS_KEY=$(get R2_SECRET_ACCESS_KEY)
for v in R2_ENDPOINT R2_BUCKET R2_ACCESS_KEY_ID R2_SECRET_ACCESS_KEY; do
  [ -n "${!v}" ] || { echo "missing $v in $ENV_FILE"; exit 2; }
done
R2_ENDPOINT=${R2_ENDPOINT%/}
case $R2_ENDPOINT in https://*) ;; *) R2_ENDPOINT=https://$R2_ENDPOINT ;; esac
cat >"$WORK/env" <<ENVEOF
AWS_ACCESS_KEY_ID=$R2_ACCESS_KEY_ID
AWS_SECRET_ACCESS_KEY=$R2_SECRET_ACCESS_KEY
AWS_DEFAULT_REGION=auto
RESTIC_PASSWORD=$PASSWORD
RESTIC_REPOSITORY=s3:$R2_ENDPOINT/$R2_BUCKET/$PREFIX
ENVEOF
chmod 600 "$WORK/env"

restic() { docker run --rm --env-file "$WORK/env" "$@"; }
now() { date +%s.%N; }
elapsed() { awk -v a="$1" -v b="$2" 'BEGIN{printf "%.2f", b-a}'; }
fail=0
check() { if [ "$2" = ok ]; then echo "PASS: $1"; else echo "FAIL: $1"; fail=1; fi; }

cleanup() {
  echo "== cleanup"
  docker rm -f "$APP" >/dev/null 2>&1
  docker volume rm "$VOL" "$RESTORE_VOL" >/dev/null 2>&1
  docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3 rm --recursive "s3://$R2_BUCKET/$PREFIX/" --endpoint-url "$R2_ENDPOINT" >/dev/null 2>&1
  echo "objects left under $PREFIX:"
  docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3 ls --recursive "s3://$R2_BUCKET/$PREFIX/" --endpoint-url "$R2_ENDPOINT" 2>&1 | wc -l
  echo "volumes left:"; docker volume ls -q | grep -c "$RUN" || true
  echo "containers left:"; docker ps -aq --filter "name=$RUN" | wc -l
  rm -rf "$WORK"
}
lock_s3() { docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" "$@" --endpoint-url "$R2_ENDPOINT"; }
lock_restic() { docker run --rm --env-file "$WORK/env" "$RESTIC_IMAGE" "$@"; }
count_objects() { lock_s3 s3 ls --recursive "s3://$R2_BUCKET/$PREFIX/$1" 2>/dev/null | wc -l; }

lock_proof() {
  echo "== restic $RESTIC_IMAGE, bucket $R2_BUCKET, repository $PREFIX (bucket lock mode)"
  lock_s3 s3api get-object-lock-configuration --bucket "$R2_BUCKET" 2>&1 | cut -c1-300
  lock_restic cat config >/dev/null 2>&1 || { lock_restic init >/dev/null 2>&1 && check "repository init" ok || check "repository init" no; }
  docker volume create "$VOL" >/dev/null
  docker run -d --name "$APP" -v "$VOL":/data alpine:3.20 sh -c 'sleep 3600' >/dev/null
  docker exec "$APP" sh -c 'mkdir -p /data/sub; head -c 2000000 /dev/urandom >/data/big.bin; echo one >/data/sub/a.txt'
  backup first && check "first backup with lock on" ok || check "first backup with lock on" no
  docker exec "$APP" sh -c 'echo two >/data/sub/a.txt'
  SUMS=$(docker exec "$APP" sh -c 'cd /data && find . -type f | sort | xargs sha256sum')
  backup second && check "second backup with lock on" ok || check "second backup with lock on" no
  docker volume create "$RESTORE_VOL" >/dev/null
  docker run --rm --env-file "$WORK/env" -v "$RESTORE_VOL":/restore "$RESTIC_IMAGE" restore latest --target /restore >/dev/null 2>&1
  GOT=$(docker run --rm -v "$RESTORE_VOL":/restore alpine:3.20 sh -c 'cd /restore/data && find . -type f | sort | xargs sha256sum')
  [ "$GOT" = "$SUMS" ] && check "restore with lock on, checksums match" ok || check "restore with lock on" no
  local snap gone
  snap=$(lock_s3 s3api list-objects-v2 --bucket "$R2_BUCKET" --prefix "$PREFIX/snapshots/" --query 'sort_by(Contents,&LastModified)[-1].Key' --output text 2>/dev/null)
  if lock_s3 s3api delete-object --bucket "$R2_BUCKET" --key "$snap" >/dev/null 2>"$WORK/del.err"; then
    gone=$(lock_s3 s3api head-object --bucket "$R2_BUCKET" --key "$snap" 2>&1 | grep -c ContentLength)
    [ "$gone" != 0 ] && check "delete of new snapshot refused (delete returned ok, object still present)" ok || check "delete of new snapshot refused" no
  else
    echo "refused: $(tr '\n' ' ' <"$WORK/del.err" | cut -c1-200)"; check "delete of new snapshot refused" ok
  fi
  echo "== restic forget --prune (keep last 1)"
  timeout 150 docker run --rm --env-file "$WORK/env" "$RESTIC_IMAGE" forget --prune --keep-last 1 2>&1 | tail -n 15 | cut -c1-200
  echo "snapshots left:"; lock_restic snapshots 2>&1 | tail -n 8
  lock_restic check 2>&1 | tail -n 3
  echo "objects in data/index/snapshots: $(count_objects data/) / $(count_objects index/) / $(count_objects snapshots/) (repository left in place)"
}

lock_cleanup() {
  local left before after rc restored
  echo "== cleanup-only, repository $PREFIX"
  before=$(lock_restic snapshots --json 2>/dev/null | grep -o '"id"' | wc -l)
  echo "snapshots before: $before"
  timeout 150 docker run --rm --env-file "$WORK/env" "$RESTIC_IMAGE" forget --prune --keep-last 1 --group-by "" >"$WORK/prune.out" 2>&1; rc=$?
  tail -n 15 "$WORK/prune.out" | cut -c1-200
  [ $rc = 0 ] && check "forget --prune keep-last 1 succeeded" ok || check "forget --prune keep-last 1 (exit $rc)" no
  after=$(lock_restic snapshots --json 2>/dev/null | grep -o '"id"' | wc -l)
  echo "snapshots after: $after"
  [ "$after" = 1 ] && check "one snapshot kept ($before before)" ok || check "one snapshot kept (found $after)" no
  docker volume create "$RESTORE_VOL" >/dev/null
  docker run --rm --env-file "$WORK/env" -v "$RESTORE_VOL":/restore "$RESTIC_IMAGE" restore latest --target /restore >/dev/null 2>&1
  restored=$(docker run --rm -v "$RESTORE_VOL":/restore alpine:3.20 sh -c 'find /restore -type f | wc -l')
  [ "$restored" -gt 0 ] && check "kept snapshot restores ($restored files)" ok || check "kept snapshot restores" no
  if [ $fail != 0 ]; then echo "repository $PREFIX left in place"; return; fi
  lock_s3 s3 rm --recursive "s3://$R2_BUCKET/$PREFIX/" 2>&1 | tail -n 3 | cut -c1-200
  left=$(count_objects ""); echo "objects left under $PREFIX: $left"
  [ "$left" = 0 ] && check "locktest repository removed after lock expiry" ok || check "locktest repository removed (lock may not have expired yet)" no
  [ "$left" = 0 ] && rm -f "$PASS_FILE"
}

if [ "$MODE" != basic ]; then
  backup() {
    local t0 t1 rc
    t0=$(now); docker pause "$APP" >/dev/null
    docker run --rm --env-file "$WORK/env" -v "$VOL":/data:ro "$RESTIC_IMAGE" backup /data --host proof >/dev/null 2>&1; rc=$?
    docker unpause "$APP" >/dev/null; t1=$(now)
    echo "$1 upload: app paused $(elapsed "$t0" "$t1") s (exit $rc)"
    return $rc
  }
  trap 'docker rm -f "$APP" >/dev/null 2>&1; docker volume rm "$VOL" "$RESTORE_VOL" >/dev/null 2>&1; rm -rf "$WORK"' EXIT
  if [ "$MODE" = lock ]; then lock_proof; else lock_cleanup; fi
  [ $fail = 0 ] && echo "ALL CHECKS PASSED" || echo "SOME CHECKS FAILED"
  exit $fail
fi
trap cleanup EXIT

echo "== restic $RESTIC_IMAGE, bucket $R2_BUCKET, prefix $PREFIX"
docker volume create "$VOL" >/dev/null
docker run -d --name "$APP" -v "$VOL":/data alpine:3.20 sh -c 'sleep 3600' >/dev/null
docker exec "$APP" sh -c 'mkdir -p /data/sub; head -c 5000000 /dev/urandom >/data/big.bin; echo hello >/data/sub/a.txt'
SUMS=$(docker exec "$APP" sh -c 'cd /data && find . -type f | sort | xargs sha256sum')
echo "source checksums:"; echo "$SUMS"

restic "$RESTIC_IMAGE" init >/dev/null 2>&1 && check "repository init" ok || check "repository init" no

backup() {
  local t0 t1
  t0=$(now); docker pause "$APP" >/dev/null
  docker run --rm --env-file "$WORK/env" -v "$VOL":/data:ro "$RESTIC_IMAGE" backup /data --host proof >/dev/null 2>&1; local rc=$?
  docker unpause "$APP" >/dev/null; t1=$(now)
  echo "$1 upload: app paused $(elapsed "$t0" "$t1") s (exit $rc)"
  return $rc
}
backup first && check "first backup" ok || check "first backup" no
docker exec "$APP" sh -c 'echo changed >/data/sub/a.txt'
SUMS=$(docker exec "$APP" sh -c 'cd /data && find . -type f | sort | xargs sha256sum')
backup second && check "second backup" ok || check "second backup" no

docker volume create "$RESTORE_VOL" >/dev/null
docker run --rm --env-file "$WORK/env" -v "$RESTORE_VOL":/restore "$RESTIC_IMAGE" restore latest --target /restore >/dev/null 2>&1
GOT=$(docker run --rm -v "$RESTORE_VOL":/restore alpine:3.20 sh -c 'cd /restore/data && find . -type f | sort | xargs sha256sum')
[ "$GOT" = "$SUMS" ] && check "restored checksums match (fresh container, no source volume)" ok || check "restored checksums match" no

echo "== delete with the Runner's key"
KEY=$(docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3api list-objects-v2 --bucket "$R2_BUCKET" --prefix "$PREFIX/data/" --max-items 1 --endpoint-url "$R2_ENDPOINT" --query 'Contents[0].Key' --output text 2>/dev/null)
if docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3api delete-object --bucket "$R2_BUCKET" --key "$KEY" --endpoint-url "$R2_ENDPOINT" >/dev/null 2>"$WORK/del.err"; then
  STILL=$(docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3api head-object --bucket "$R2_BUCKET" --key "$KEY" --endpoint-url "$R2_ENDPOINT" 2>&1 | grep -c ContentLength)
  [ "$STILL" = 0 ] && echo "RESULT: delete ACCEPTED, object gone (key can delete; needs a lock or narrower key)" || echo "RESULT: delete returned ok but object still present"
else
  echo "RESULT: delete REFUSED: $(tr '\n' ' ' <"$WORK/del.err" | cut -c1-200)"
fi
echo "bucket lock configuration:"
docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3api get-object-lock-configuration --bucket "$R2_BUCKET" --endpoint-url "$R2_ENDPOINT" 2>&1 | cut -c1-200
echo "bucket versioning:"
docker run --rm --env-file "$WORK/env" "$AWSCLI_IMAGE" s3api get-bucket-versioning --bucket "$R2_BUCKET" --endpoint-url "$R2_ENDPOINT" 2>&1 | cut -c1-200

[ $fail = 0 ] && echo "ALL CHECKS PASSED" || echo "SOME CHECKS FAILED"
exit $fail
