#!/usr/bin/env bash
set -uo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
script=$root/scripts/ci/pre-pr-check.sh
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failures=0
expect() { # name expected-exit command...
  local name=$1 want=$2; shift 2
  "$@" >"$tmp/out" 2>&1; local got=$?
  if [ "$got" = "$want" ]; then echo "ok   $name"; else echo "FAIL $name (exit $got, wanted $want)"; sed 's/^/     /' "$tmp/out"; failures=1; fi
}
has() { grep -q -- "$2" "$tmp/out" && echo "ok   $1" || { echo "FAIL $1"; sed 's/^/     /' "$tmp/out"; failures=1; }; }

mkdir "$tmp/bin"
for tool in dotnet npm npx docker; do printf '#!/bin/sh\necho %s >>"%s/started"\n' "$tool" "$tmp" >"$tmp/bin/$tool"; chmod +x "$tmp/bin/$tool"; done
export PATH=$tmp/bin:$PATH
check() { bash "$script" --changed "$tmp/changed" --body "$tmp/draft"; }

printf 'src/Automaton.Api/Program.cs\nscripts/foo.sh\n' >"$tmp/changed"
printf 'Closes #1\n\n**How verified:**\nit works\n\n**Docs:** none\n' >"$tmp/draft"
expect "an incomplete draft is refused" 1 check
has "missing headings named" "FAIL  description: missing: Risk, How to revert"
has "missing proof named" "FAIL  proof: How verified lacks"

printf '**How verified:**\n```\n$ cmd\nok\n```\n\n**Risk:** low\n**How to revert:** revert\n**Docs:** none\n' >"$tmp/draft"
expect "a draft without an issue is refused" 1 check
has "missing issue named" "FAIL  description: names no issue"

sed -i '1i Closes #1\n' "$tmp/draft"
expect "a complete draft passes" 0 check

printf 'README.md\n' >"$tmp/changed"
printf 'Part of #1\n\n**How verified:** read it\n**Risk:** low\n**How to revert:** revert\n**Docs:** README\n' >"$tmp/draft"
expect "a docs change needs no proof" 0 check

printf '+++ b/scripts/foo.sh\n+# one\n+# two\n+# three\n+# four\n' >"$tmp/diff"
with_diff() { bash "$script" --changed "$tmp/changed" --diff "$tmp/diff" --body "$tmp/draft"; }
expect "many new comments without a reason are refused" 1 with_diff
has "missing reason named" "FAIL  comments: 4 comment lines added"
printf '\nComments: they explain the limit\n' >>"$tmp/draft"
expect "many new comments with a reason pass" 0 with_diff

expect "no draft is a usage error" 2 bash "$script" --changed "$tmp/changed"
[ ! -e "$tmp/started" ] && echo "ok   no test was started" || { echo "FAIL started: $(cat "$tmp/started")"; failures=1; }

exit $failures
