#!/usr/bin/env bash
# agent-studio-check.sh refuses a non-test API host, prints no secrets, and no runner-01 address is hardcoded (#2168).
set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
s="$repo/scripts/agent-studio-check.sh"
tmp="$(mktemp -d)"; trap 'kill "${listener:-}" 2>/dev/null || true; rm -rf "$tmp"' EXIT
pw='S3cret-Pass$word'; tok='tok-ABC123-token'
cat > "$tmp/accounts.env" <<EOT
AUTOMATON_TEST_API_URL=https://api.test.example
AUTOMATON_TEST_STUDIO_URL=https://studio.test.example
AUTOMATON_TEST_ADMIN_EMAIL=admin@test.example
AUTOMATON_TEST_ADMIN_PASSWORD=$pw
AUTOMATON_TEST_TOKEN=$tok
EOT
export AUTOMATON_TEST_ACCOUNTS="$tmp/accounts.env"
bash -n "$s"
fail() { echo "FAIL: $*" >&2; exit 1; }
"$s" --check-api https://api.test.example https://api.test.example || fail "test API refused"
if out="$("$s" --check-api https://api.prod.example https://api.test.example 2>&1)"; then fail "non-test host accepted"; fi
if out2="$(AUTOMATON_STUDIO_CHECK_API=https://api.prod.example "$s" 2>&1)"; then fail "override accepted"; fi
grep -q refused <<<"$out2" || fail "no refusal message"
for o in "$out" "$out2"; do
  [[ "$o" != *"$pw"* && "$o" != *"$tok"* && "$o" != *admin@test.example* ]] || fail "output leaks a secret"
done
if grep -rniE 'runner-01' "$s" "$repo/.github/workflows/server-release.yml" "$repo/.agents/skills/automaton-verify-release"; then fail "runner-01 address hardcoded"; fi
mkdir -p "$tmp/home"
exec 8>"$tmp/home/.agent-studio-check.lock"; flock 8
if busy="$(HOME="$tmp/home" TMPDIR="$tmp" AUTOMATON_STUDIO_CHECK_WAIT=0 "$s" 2>&1 8>&-)"; then fail "two checks at once"; fi
grep -q "waiting up to 0s" <<<"$busy" || fail "a second check with its own TMPDIR did not say that it waits: $busy"
exec 8>&-
python3 -c 'import socket,sys,time
s=socket.socket(); s.bind(("127.0.0.1",0)); s.listen(); open(sys.argv[1],"w").write(str(s.getsockname()[1])); time.sleep(60)' "$tmp/port" &
listener=$!
for _ in $(seq 1 50); do [[ -s "$tmp/port" ]] && break; sleep 0.1; done
if used="$(HOME="$tmp/home" AUTOMATON_STUDIO_CHECK_PORT="$(cat "$tmp/port")" "$s" 2>&1)"; then fail "started on a used port"; fi
grep -q "already in use" <<<"$used" || fail "no message for a used port: $used"
echo "agent-studio-check test passed"
