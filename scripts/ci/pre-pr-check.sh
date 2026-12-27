#!/usr/bin/env bash
# Before the PR opens: the merge gate's rows on the PR draft's text. Starts no tests: CI runs the full sets (#2689).
# Usage: scripts/ci/pre-pr-check.sh --body <pr-body-file> [--base <ref>] [--changed <file-of-paths>]
set -uo pipefail

root=$(git rev-parse --show-toplevel)
base=origin/main
body=
changed_file=
while [ $# -gt 0 ]; do
  case "$1" in
    --base) base=${2:?}; shift 2 ;;
    --body) body=${2:?}; shift 2 ;;
    --changed) changed_file=${2:?}; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
[ -s "$body" ] || { echo "name the PR description file: --body <file>" >&2; exit 2; }
if [ -n "$changed_file" ]; then
  changed=$(cat "$changed_file")
else
  changed=$( { git -C "$root" diff --name-only "$base"...HEAD; git -C "$root" diff --name-only HEAD; git -C "$root" ls-files --others --exclude-standard; } | sort -u)
fi

CHANGED="$changed" python3 - "$root/.agents/tools/merge-gate.py" "$body" <<'PY'
import importlib.util, os, sys
spec = importlib.util.spec_from_file_location("merge_gate", sys.argv[1])
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)
pr = {"paths": [p for p in os.environ["CHANGED"].splitlines() if p], "author": {}}
body = open(sys.argv[2], encoding="utf-8").read()
rows = [gate.description_row(pr, body), gate.proof_row(pr, body) or ("PASS", "proof", "the changed areas need no proof")]
for row in rows:
    print(f"{row[0]}  {row[1]}: {row[2]}")
sys.exit(any(row[0] == "FAIL" for row in rows))
PY
