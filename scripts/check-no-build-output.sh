#!/usr/bin/env bash
# Fails when the diff between two commits ADDS files under dist/, bin/, obj/ or node_modules/.
# Usage: check-no-build-output.sh <base-sha> <head-sha>   (only git diff runs; nothing from the PR is executed)
set -euo pipefail
base="${1:?base sha}"; head="${2:?head sha}"
bad=$(git diff --name-only --diff-filter=AR "$base...$head" | grep -E '(^|/)(dist|bin|obj|node_modules)/' || true)
if [ -n "$bad" ]; then
  echo "Build output must not be committed. Remove these files from the pull request:" >&2
  echo "$bad" | head -50 >&2
  exit 1
fi
echo "No build output added."
