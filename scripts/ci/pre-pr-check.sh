#!/usr/bin/env bash
# Before the PR opens: the merge gate's rows and the comment check on the PR draft's text. Starts no tests: CI runs the full sets (#2689).
# Usage: scripts/ci/pre-pr-check.sh --body <pr-body-file> [--base <ref>] [--changed <file-of-paths> --diff <file>]
set -uo pipefail

root=$(git rev-parse --show-toplevel)
base=origin/main
body=
changed_file=
diff_file=
while [ $# -gt 0 ]; do
  case "$1" in
    --base) base=${2:?}; shift 2 ;;
    --body) body=${2:?}; shift 2 ;;
    --changed) changed_file=${2:?}; shift 2 ;;
    --diff) diff_file=${2:?}; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
[ -s "$body" ] || { echo "name the PR description file: --body <file>" >&2; exit 2; }
if [ -n "$changed_file" ]; then
  changed=$(cat "$changed_file")
else
  changed=$( { git -C "$root" diff --name-only "$base"...HEAD; git -C "$root" diff --name-only HEAD; git -C "$root" ls-files --others --exclude-standard; } | sort -u)
fi

diff=$(mktemp)
trap 'rm -f "$diff"' EXIT
if [ -n "$diff_file" ]; then
  cat "$diff_file" >"$diff"
elif [ -z "$changed_file" ]; then
  start=$(git -C "$root" merge-base "$base" HEAD) && git -C "$root" diff -U0 "$start" >"$diff" || { echo "could not compare with $base" >&2; exit 2; }
fi

CHANGED="$changed" python3 - "$root/.agents/tools" "$body" "$diff" <<'PY'
import importlib.util, os, sys
def tool(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), os.path.join(sys.argv[1], name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module
gate, comments = tool("merge-gate"), tool("new-comments")
pr = {"paths": [p for p in os.environ["CHANGED"].splitlines() if p], "author": {}}
body = open(sys.argv[2], encoding="utf-8").read()
rows = [gate.description_row(pr, body), gate.proof_row(pr, body) or ("PASS", "proof", "the changed areas need no proof")]
failed, message = comments.check(open(sys.argv[3], encoding="utf-8", errors="replace").read(), body)
rows.append(("FAIL" if failed else "PASS", "comments", message))
for row in rows:
    print(f"{row[0]}  {row[1]}: {row[2]}")
sys.exit(any(row[0] == "FAIL" for row in rows))
PY
