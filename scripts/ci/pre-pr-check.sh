#!/usr/bin/env bash
# Before the PR opens: run the checks CI would run for the changed paths, and the merge gate's proof row on the PR draft.
# Usage: scripts/ci/pre-pr-check.sh [--base <ref>] [--body <pr-body-file>] [--changed <file-of-paths>]
# Env: PRE_PR_WORKFLOW overrides .github/workflows/tests.yml (tests only).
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
cd "$root"
workflow=${PRE_PR_WORKFLOW:-.github/workflows/tests.yml}

if [ -n "$changed_file" ]; then
  changed=$(cat "$changed_file")
else
  changed=$( { git diff --name-only "$base"...HEAD; git diff --name-only HEAD; git ls-files --others --exclude-standard; } | sort -u)
fi

failed=0
fail() { echo "FAIL  $1"; failed=1; }

if grep -Eq '^(docker/|scripts/|\.github/workflows/)' <<<"$changed"; then
  echo "== Migration script tests (steps of the 'scripts' job in $workflow)"
  steps=$(python3 - "$workflow" <<'PY'
import re, sys
lines = open(sys.argv[1]).read().splitlines()
in_job = False
i = 0
while i < len(lines):
    line = lines[i]
    if re.match(r"^  scripts:\s*$", line):
        in_job = True
    elif in_job and re.match(r"^  \S", line):
        break
    elif in_job:
        m = re.match(r"^\s+- run:\s*(.*)$", line)
        if m:
            cmd = m.group(1).strip()
            if cmd in ("|", ">", "|-"):
                block = []
                i += 1
                while i < len(lines) and re.match(r"^\s{10,}\S", lines[i]):
                    block.append(lines[i].strip())
                    i += 1
                i -= 1
                for part in block:
                    print(part)
            elif cmd:
                print(cmd)
    i += 1
PY
)
  while IFS= read -r step; do
    [ -n "$step" ] || continue
    case "$step" in
      *apt-get*) continue ;;
      *pre-pr-check-test*) continue ;;
    esac
    if [[ "$step" == sudo* ]] && ! sudo -n true 2>/dev/null; then
      echo "SKIP  $step (needs passwordless sudo; CI runs it)"
      continue
    fi
    if bash -c "$step" >/tmp/pre-pr-step.$$ 2>&1; then
      echo "PASS  $step"
    else
      tail -n 20 /tmp/pre-pr-step.$$
      fail "$step"
    fi
  done <<<"$steps"
  rm -f /tmp/pre-pr-step.$$
fi

if grep -Eq '^src/Automaton\.(Runner|Api)/' <<<"$changed"; then
  for project in Runner Api; do
    grep -q "^src/Automaton\.$project/" <<<"$changed" || continue
    echo "== dotnet test Automaton.$project.Tests"
    dotnet test "src/UnitTests/Automaton.$project.Tests" -p:WarningsAsErrors='nullable%3BNU1902%3BNU1903%3BNU1904' >/dev/null 2>&1 \
      && echo "PASS  Automaton.$project.Tests" || fail "Automaton.$project.Tests"
  done
fi

if [ -n "$body" ]; then
  echo "== merge gate proof row on the PR draft"
  CHANGED="$changed" python3 - "$root/.agents/tools/merge-gate.py" "$body" <<'PY' || failed=1
import importlib.util, os, sys
spec = importlib.util.spec_from_file_location("merge_gate", sys.argv[1])
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)
pr = {"paths": [p for p in os.environ["CHANGED"].splitlines() if p], "author": {}}
row = gate.proof_row(pr, open(sys.argv[2]).read())
if row is None:
    print("PASS  proof: the changed areas need no proof")
else:
    print(f"{row[0]}  {row[1]}: {row[2]}")
    sys.exit(1 if row[0] == "FAIL" else 0)
PY
fi
exit "$failed"
