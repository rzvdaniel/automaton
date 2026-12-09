#!/usr/bin/env bash
# The website image takes the docs from the release commit and everything else from main; the deploy workflows need the approval environment.
set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
cd "$tmp"
git init -q -b main . && git config user.email t@t && git config user.name t
mkdir -p src/automaton-vue/docs; echo docs-old > src/automaton-vue/docs/a.md; echo gone > src/automaton-vue/docs/gone.md; echo code-old > code.txt
git add -A; git commit -qm one; release=$(git rev-parse HEAD)
echo docs-new > src/automaton-vue/docs/a.md; git rm -q src/automaton-vue/docs/gone.md; echo new > src/automaton-vue/docs/new.md; echo code-new > code.txt
git add -A; git commit -qm two; git update-ref refs/remotes/origin/main HEAD
bash "$repo/scripts/ci/website-build-context.sh" "$release"
[[ "$(cat code.txt)" == code-new ]]
[[ "$(cat src/automaton-vue/docs/a.md)" == docs-old ]]
[[ -f src/automaton-vue/docs/gone.md && ! -e src/automaton-vue/docs/new.md ]]
git reset -q --hard; git clean -fdq; git checkout -q -b side "$release"; echo x > side.txt; git add -A; git commit -qm side; off=$(git rev-parse HEAD); git checkout -q main
if bash "$repo/scripts/ci/website-build-context.sh" "$off" 2>/dev/null; then echo "commit not on main accepted"; exit 1; fi
if bash "$repo/scripts/ci/website-build-context.sh" main 2>/dev/null; then echo "branch name accepted"; exit 1; fi

python3 - "$repo/.github/workflows" <<'PY'
import re, sys
d = sys.argv[1]
def read(n): return open(f"{d}/{n}").read()
for name in ("deploy-website.yml", "deploy-production.yml"):
    t = read(name)
    on = t.split("\njobs:")[0]
    assert "workflow_dispatch" in on and not re.search(r"^\s+(push|pull_request|schedule|workflow_run):", on, re.M), f"{name} has an automatic trigger"
    deploy = t.split("\n  deploy:")[1].split("\n  scan:")[0] if name == "deploy-production.yml" else t.split("\n  deploy:")[1]
    assert "environment: production" in deploy, f"{name} deploy job has no approval environment"
    assert "automaton-deploy-website $MAIN_SHA $DOCS_SHA $IMAGE_DIGEST" in deploy or "deploy-website-over-ssh.sh" in deploy, f"{name} does not use the image path"
    assert "docker build" not in t and "update.sh" not in read("deploy-website.yml")
image = read("website-image.yml")
assert "workflow_call" in image and "environment:" not in image and "ssh" not in image
assert "packages: write" in image and "push: true" in image and "website-build-context.sh" in image
PY
echo PASS
