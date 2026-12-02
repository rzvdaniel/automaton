#!/usr/bin/env bash
# The verify-release skill must send website checks to the test-server website (#2056); the release job must deploy it.
set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
skill="$repo/.agents/skills/automaton-verify-release/SKILL.md"
grep -q 'https://runner-01.automaton.monster/' "$skill" || { echo "skill no longer names the test-server website URL"; exit 1; }
grep -q 'automaton-deploy-website "\$VERSION"' "$repo/.github/workflows/server-release.yml" || { echo "upgrade-test-server no longer deploys the website"; exit 1; }
echo PASS
