#!/usr/bin/env bash
# #2045: the run job of agent-issue.yml must have no concurrency group; GitHub cancels all but one waiting run in a group.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
has_group() { python3 - "$1" <<'PY'
import re, sys
s = open(sys.argv[1], encoding="utf-8").read()
job = re.search(r"^  run:\n(.*?)(?=^  \S)", s, re.S | re.M).group(1)
sys.exit(0 if re.search(r"^    concurrency:", job, re.M) else 1)
PY
}
if has_group "$root/.github/workflows/agent-issue.yml"; then echo "FAIL: agent-issue.yml run job has a concurrency group (#2045)"; exit 1; fi
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
printf 'jobs:\n  run:\n    concurrency:\n      group: agent\n    runs-on: x\n  finish:\n    runs-on: y\n' > "$t/bad.yml"
has_group "$t/bad.yml" || { echo "FAIL: test does not catch a concurrency group"; exit 1; }
echo "PASS agent-issue-queue-test"
