#!/usr/bin/env bash
# backup_warnings: a database dump that shrank by more than half is reported; a steady one is not.
#   scripts/tests/backup-warnings-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
source <(sed -n '/^# warnings:begin/,/^# warnings:end/p' "$repo/docker/install/backup.sh")
mkdir "$work/first" "$work/second" "$work/third"
head -c 1000 /dev/zero > "$work/first/database.dump"
backup_warnings "$work/first" ''
[[ ! -s "$work/first/warnings.txt" ]] || fail "the first backup got a warning: $(cat "$work/first/warnings.txt")"
head -c 100 /dev/zero > "$work/second/database.dump"
backup_warnings "$work/second" "$work/first"
grep -q 'database dump shrank' "$work/second/warnings.txt" || fail 'no database shrink warning'
head -c 900 /dev/zero > "$work/third/database.dump"
backup_warnings "$work/third" "$work/first"
[[ ! -s "$work/third/warnings.txt" ]] || fail 'a steady dump got a warning'
echo PASS
