#!/usr/bin/env bash
# The CI checks may read only files docker/install/backup.sh still writes into a backup (#2463).
#   bash scripts/tests/ci-backup-files-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
fail() { echo "FAIL: $*" >&2; exit 1; }
removed=()
for path in app-data/manifest.tsv app-data; do
    grep -Eq "(mkdir|cp|mv|>|tar).*${path}" <(grep -v "sha256sum\|find app-data\|os.path" "$repo/docker/install/backup.sh") || removed+=("$path")
done
((${#removed[@]})) || fail 'the test should find app-data no longer written by backup.sh; update it if backup.sh writes it again'
for path in "${removed[@]}"; do
    if hits=$(grep -n -- "$path" "$repo"/scripts/ci/*.sh); then fail "a CI check reads $path, which backup.sh no longer writes: $hits"; fi
done
echo 'ci-backup-files-test ok'
