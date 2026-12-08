#!/usr/bin/env bash
# Prepares the checkout for the website image: everything from the current checkout (main), except the user docs,
# which come from the commit of the release that production runs. Usage: website-build-context.sh DOCS_SHA
set -euo pipefail
docs_sha="${1:-}"
[[ "$docs_sha" =~ ^[0-9a-f]{40}$ ]] || { echo "usage: website-build-context.sh DOCS_SHA (40-character commit)" >&2; exit 1; }
git merge-base --is-ancestor "$docs_sha" origin/main || { echo "refused: $docs_sha is not on main." >&2; exit 1; }
docs=src/automaton-vue/docs
rm -rf "$docs"
git archive "$docs_sha" "$docs" | tar -x
echo "Website docs taken from $docs_sha; everything else from $(git rev-parse HEAD)."
