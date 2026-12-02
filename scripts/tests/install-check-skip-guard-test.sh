#!/usr/bin/env bash
# Gate test for the release install-check skip guard (#2051).
#   bash scripts/tests/install-check-skip-guard-test.sh
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
guard="$repo/scripts/ci/install-check-skip-guard.sh"
fail_test() { echo "FAIL: $*" >&2; exit 1; }

bash -n "$guard"
[[ -s "$repo/.github/release-install-paths.txt" ]] || fail_test 'guarded paths file missing or empty'

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fix="$work/fixture"
mkdir -p "$fix"
cd "$fix"
git init -q
git config user.email 'guard-test@example.com'
git config user.name 'guard-test'
git config commit.gpgsign false
mkdir -p src/automaton-vue docker/nginx
echo base > src/automaton-vue/page.md
echo base > docker/nginx/website.conf
git add -A
git commit -qm base
git tag server-v0.0.1

refused() { # file: changing it must refuse the skip and name it
  git reset -q --hard server-v0.0.1
  mkdir -p "$(dirname "$1")"
  echo change >> "$1"
  git add -A
  git commit -qm "change $1"
  local out
  if out=$(bash "$guard" server-v0.0.1 HEAD 2>&1); then
    fail_test "expected $1 to refuse the skip, got: $out"
  fi
  [[ "$out" == "skip_install_check refused: install/upgrade paths changed: "*"$1"* ]] \
    || fail_test "unexpected refusal message for $1: $out"
}

# 1. Every guarded family refuses the skip.
refused scripts/install-automaton.sh
refused scripts/update-automaton.sh
refused scripts/uninstall-automaton.sh
refused docker/install/compose.yaml
refused docker/production-host/Dockerfile
refused docker/runner/entrypoint.sh
refused docker/host-maintenance/cleanup.sh
refused docker/mysql/init.sql
refused docker/traefik/traefik.yml
refused docker/Dockerfile.server
refused src/Automaton.Infrastructure/Migrations/20240101000000_AddThing.cs
refused scripts/ci/release-install-check.sh
echo 'install-check-skip-guard-test: refuse ok'

# 1b. Moving a guarded file out of a guarded path still refuses (no rename detection).
git reset -q --hard server-v0.0.1
mkdir -p scripts
echo base > scripts/update-automaton.sh
git add -A
git commit -qm 'add update script'
git tag -f server-v0.0.2 >/dev/null
git mv scripts/update-automaton.sh scripts/other.sh
git commit -qm 'rename guarded file'
if out=$(bash "$guard" server-v0.0.2 HEAD 2>&1); then
  fail_test "expected a renamed guarded file to refuse the skip, got: $out"
fi
[[ "$out" == *scripts/update-automaton.sh* ]] || fail_test "rename refusal did not name the old path: $out"
echo 'install-check-skip-guard-test: rename ok'

# 2. Website pages, nginx, workflows and docs allow the skip.
git reset -q --hard server-v0.0.1
echo change >> src/automaton-vue/page.md
echo change >> docker/nginx/website.conf
mkdir -p .github/workflows src/automaton-vue/docs
echo change > .github/workflows/docs-check.yml
echo change > src/automaton-vue/docs/guide.md
git add -A
git commit -qm 'website only'
out=$(bash "$guard" server-v0.0.1 HEAD 2>&1) \
  || fail_test "expected website-only changes to allow the skip: $out"
[[ "$out" == 'skip_install_check allowed: '* ]] || fail_test "unexpected allow message: $out"
echo 'install-check-skip-guard-test: allow ok'

# 3. Fail closed: no previous tag, or an unknown ref, refuses.
if out=$(bash "$guard" '' HEAD 2>&1); then
  fail_test 'expected an empty previous tag to refuse the skip'
fi
[[ "$out" == 'skip_install_check refused: '* ]] || fail_test "unexpected empty-tag message: $out"
if out=$(bash "$guard" server-v9.9.9 HEAD 2>&1); then
  fail_test 'expected an unknown previous tag to refuse the skip'
fi
[[ "$out" == 'skip_install_check refused: '* ]] || fail_test "unexpected unknown-tag message: $out"
echo 'install-check-skip-guard-test: fail-closed ok'

# 4. The workflow's validate step calls the guard.
wf="$repo/.github/workflows/server-release.yml"
awk '/^  validate:/{in_validate=1} in_validate && /^  [a-z-]+:/ && !/^  validate:/{in_validate=0} in_validate' "$wf" \
  | grep -q 'install-check-skip-guard\.sh' \
  || fail_test 'validate job in server-release.yml no longer calls install-check-skip-guard.sh'
grep -q 'Emergency only' "$wf" \
  && fail_test 'server-release.yml still calls the skip input Emergency only'
echo 'install-check-skip-guard-test: workflow wiring ok'

echo 'install-check-skip-guard-test: ok'
