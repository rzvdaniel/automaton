#!/usr/bin/env bash
# Removes the pre-release mark from an existing server release (#2742). Started by publish-release.yml.
set -euo pipefail
version=${1:?Usage: publish-release.sh X.Y.Z}
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Invalid version: $version" >&2; exit 1; }
tag="server-v$version"
state=$(gh release view "$tag" --json isDraft,isPrerelease --jq '"\(.isDraft) \(.isPrerelease)"') || { echo "Release $tag does not exist." >&2; exit 1; }
[[ "$state" != true* ]] || { echo "Release $tag is a draft." >&2; exit 1; }
if [[ "$state" == "false false" ]]; then echo "Release $tag is already published."; exit 0; fi
body=$(mktemp)
gh release view "$tag" --json body --jq .body > "$body"
python3 - "$body" <<'PY'
import sys
sys.path.insert(0, 'scripts/ci')
from pathlib import Path
import importlib.util
spec = importlib.util.spec_from_file_location('hold_back_notes', 'scripts/ci/hold-back-notes.py')
module = importlib.util.module_from_spec(spec); spec.loader.exec_module(module)
path = Path(sys.argv[1]); path.write_text(module.strip(path.read_text()))
PY
gh release edit "$tag" --prerelease=false --latest --notes-file "$body"
echo "Published $tag."
