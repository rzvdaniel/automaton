#!/usr/bin/env bash
# Test agent-finish-pr.sh with fake gh and merge-gate: only a PR failing on review/security starts a reviewer run.
set -euo pipefail
tools=$(cd "$(dirname "$0")" && pwd)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
mkdir "$t/bin" "$t/tools"
cp "$tools/agent-finish-pr.sh" "$t/tools/"
cat > "$t/bin/gh" <<'SH'
#!/bin/sh
case "$1 $2" in
  "pr list") echo "${FAKE_PRS:-11 12 13 14}" ;;
  "pr view") echo "agent/5-test" ;;
  "run list") echo "${FAKE_ACTIVE_IC:-0}" ;;
  *) exit 0 ;;
esac
SH
chmod +x "$t/bin/gh"; printf '#!/bin/sh\nshift; shift\nexit 0\n' > "$t/bin/timeout"; chmod +x "$t/bin/timeout"
cat > "$t/tools/merge-gate.py" <<'PY'
import sys
pr = sys.argv[1]
if "--merge" in sys.argv:
    with open(sys.argv[0] + ".merged", "a") as f:
        f.write(pr + "\n")
    sys.exit(0)
if pr == "11": print("PASS  review: ok\nMERGE GATE: PASS"); sys.exit(0)
if pr == "12": print("FAIL  review: none\nFAIL  security: none\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "14": print("Traceback"); sys.exit(1)
if pr == "15": print("FAIL  review: none\nFAIL  security: none\nFAIL  install-check: pending\nFAIL  ci: not green: openapi, check\nMERGE GATE: FAIL"); sys.exit(1)
if pr == "16": print("FAIL  review: none\nFAIL  install-check: pending\nFAIL  ci: not green: unit-tests\nMERGE GATE: FAIL"); sys.exit(1)
print("FAIL  ci: red\nFAIL  review: none\nMERGE GATE: FAIL"); sys.exit(1)
PY
printf '#!/bin/sh\necho "$PROMPT_FILE $PR_URL" >> "%s/started"\n' "$t" > "$t/tools/agent-run.sh"
chmod +x "$t/tools/agent-run.sh"

# 1. Default (claude), no active install check: only PR 12 starts.
PATH="$t/bin:$PATH" AGENT_REPO=o/r NUMBER=5 bash "$t/tools/agent-finish-pr.sh" >/dev/null
[ "$(cat "$t/started")" = ".agents/jobs/finish-pr.md https://github.com/o/r/pull/12" ] || { echo "FAIL 1: $(cat "$t/started" 2>/dev/null)"; exit 1; }

# 2. Active install check with claude: PR 15 starts reviewers, PR 16 (unrelated CI failure) does not.
rm -f "$t/started"
PATH="$t/bin:$PATH" FAKE_PRS="15 16" FAKE_ACTIVE_IC=1 AGENT_REPO=o/r NUMBER=5 bash "$t/tools/agent-finish-pr.sh" >/dev/null
[ "$(cat "$t/started")" = ".agents/jobs/finish-pr.md https://github.com/o/r/pull/15" ] || { echo "FAIL 2: $(cat "$t/started" 2>/dev/null)"; exit 1; }

# 3. Active install check with agy: PR 15 starts both reviews and does NOT call merge-gate --merge.
rm -f "$t/started" "$t/tools/merge-gate.py.merged"
PATH="$t/bin:$PATH" FAKE_PRS="15 16" FAKE_ACTIVE_IC=1 AGENT_REVIEW_CLI=agy AGENT_REPO=o/r NUMBER=5 bash "$t/tools/agent-finish-pr.sh" >/dev/null
expected=$(printf '.agents/jobs/review-main.md https://github.com/o/r/pull/15\n.agents/jobs/review-security.md https://github.com/o/r/pull/15')
[ "$(cat "$t/started")" = "$expected" ] || { echo "FAIL 3: $(cat "$t/started" 2>/dev/null)"; exit 1; }
[ ! -f "$t/tools/merge-gate.py.merged" ] || { echo "FAIL 3: should not merge while install check is active"; exit 1; }
echo "PASS"
