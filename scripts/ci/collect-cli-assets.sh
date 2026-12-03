#!/usr/bin/env bash
# Prints the path of every CLI binary and checksum file a release must carry, one per line, and fails when any of the
# five platforms' files is missing or empty. Usage: collect-cli-assets.sh DIR
set -euo pipefail
dir="${1:?usage: collect-cli-assets.sh DIR}"
missing=0
for name in automaton-linux-x64 automaton-linux-arm64 automaton-osx-arm64 automaton-osx-x64 automaton-win-x64.exe; do
  for f in "$dir/$name" "$dir/$name.sha256"; do
    if [[ -s "$f" ]]; then echo "$f"; else echo "::error::Missing CLI release file: $f" >&2; missing=1; fi
  done
done
exit "$missing"
