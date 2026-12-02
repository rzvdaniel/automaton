#!/usr/bin/env bash
# Refuse a release install-check skip when install or upgrade paths changed (#2051).
#   scripts/ci/install-check-skip-guard.sh <prev-tag> <sha>
# Compares the candidate <sha> with the previous server release <prev-tag> and exits 1
# listing the changed guarded files, or 0 when the skip is allowed. Fails closed: an empty
# or unknown previous tag, an unknown commit, or a missing paths file refuses the skip.
# Guarded paths live in .github/release-install-paths.txt (one glob per line, # comments).
set -euo pipefail

[[ $# -eq 2 ]] || { echo "usage: install-check-skip-guard.sh <prev-tag> <sha>" >&2; exit 2; }
prev=$1
sha=$2
[[ -n "$prev" && -n "$sha" ]] \
  || { echo "skip_install_check refused: no previous server release to compare with" >&2; exit 1; }

script_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
patterns_file="$script_dir/../../.github/release-install-paths.txt"
[[ -f "$patterns_file" ]] \
  || { echo "skip_install_check refused: guarded paths file $patterns_file not found" >&2; exit 1; }

git rev-parse --verify --quiet "$prev^{commit}" >/dev/null \
  || { echo "skip_install_check refused: unknown previous tag '$prev'" >&2; exit 1; }
git rev-parse --verify --quiet "$sha^{commit}" >/dev/null \
  || { echo "skip_install_check refused: unknown commit '$sha'" >&2; exit 1; }

mapfile -t patterns < <(sed -e 's/^[[:space:]]*//' -e 's/[[:space:]]*$//' -e '/^#/d' -e '/^$/d' "$patterns_file")
[[ ${#patterns[@]} -gt 0 ]] \
  || { echo "skip_install_check refused: no guarded paths in $patterns_file" >&2; exit 1; }

shopt -s globstar
matched=()
while IFS= read -r file; do
  [[ -n "$file" ]] || continue
  for pattern in "${patterns[@]}"; do
    # The pattern is unquoted on purpose: the paths-file line is the glob.
    if [[ $file == $pattern ]]; then
      matched+=("$file")
      break
    fi
  done
done < <(git diff --name-only --no-renames "$prev" "$sha")

if [[ ${#matched[@]} -gt 0 ]]; then
  joined=$(printf '%s, ' "${matched[@]}")
  echo "skip_install_check refused: install/upgrade paths changed: ${joined%, }" >&2
  exit 1
fi

echo "skip_install_check allowed: no install/upgrade paths changed since $prev"
