#!/usr/bin/env bash
# The install page gives an AI one install command that leaves it able to sign in, and a way out when it used the other one (#3000).
set -euo pipefail
page=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/src/automaton-vue/docs/install.md
fail_test() { echo "FAIL: $*" >&2; exit 1; }
section=$(tr -d '\r' < "$page" | awk '/^## /{p=($0=="## For AI agents")} p')
commands=$(awk '/^```/{p=!p;next} p' <<< "$section")

grep -qE '^bash install-automaton\.sh .*--quiet' <<< "$commands" || fail_test 'the AI section has no install command'
for option in --domain --email; do grep -qE "^bash install-automaton\.sh .*$option " <<< "$commands" || fail_test "the AI's install command has no $option"; done
! grep -q -- '--admin-email' <<< "$commands" || fail_test "the AI's install command may not use --admin-email: nobody knows that password"
grep -q 'administrator already exists.*automaton login --device' <<< "$section" || fail_test 'the AI section must say how to sign in when the administrator exists'
grep -q 'Install the CLI with' <<< "$section" || fail_test 'the AI section must say how to install the CLI'
grep -q 'AI agent? Read this first.*#for-ai-agents' "$page" || fail_test 'the note at the top must send the AI to its own install command'
for installer in install.sh install.ps1; do
  grep -q 'Next: automaton login --server' "${page%/src/automaton-vue/*}/scripts/cli/$installer" || fail_test "$installer must end with the sign-in command of the docs (#3012)"
done
echo ok
