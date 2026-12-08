#!/usr/bin/env bash
# reset-two-factor.sh with a fake docker: runs the command once for one email, prints its result, never prints a secret.
#   scripts/tests/reset-two-factor-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

install=$work/install bin=$work/bin
mkdir -p "$install" "$bin"
printf 'API_IMAGE=x\nSECRET_TOKEN=hunter2-secret\n' > "$install/release.env"
printf 'CONFIG_DIR=/c\nDB_PASSWORD=db-secret-value\n' > "$install/.env"
: > "$install/compose.yaml"
cat > "$bin/docker" <<'SH'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$FAKE_DOCKER_LOG"
echo "Two-factor sign-in reset for ${@: -1}."
exit "${FAKE_DOCKER_EXIT:-0}"
SH
chmod +x "$bin/docker"
export FAKE_DOCKER_LOG=$work/docker.log PATH=$bin:$PATH
run() { bash "$repo/docker/install/reset-two-factor.sh" "$@" --install-dir "$install"; }

out=$(run me@example.com 2>&1) || fail "script failed"
[[ $(wc -l < "$FAKE_DOCKER_LOG") -eq 1 ]] || fail "docker ran $(wc -l < "$FAKE_DOCKER_LOG") times"
grep -q 'exec -T api dotnet Automaton.Api.dll reset-two-factor me@example.com$' "$FAKE_DOCKER_LOG" || fail "wrong command: $(cat "$FAKE_DOCKER_LOG")"
[[ $out == *"reset for me@example.com"* ]] || fail "result not printed: $out"
for secret in hunter2-secret db-secret-value; do
    [[ $out != *"$secret"* ]] || fail "secret printed"
done

: > "$FAKE_DOCKER_LOG"
set +e
FAKE_DOCKER_EXIT=1 run me@example.com >/dev/null 2>&1; [[ $? -eq 1 ]] || fail "failure status not passed on"
run >/dev/null 2>&1; [[ $? -eq 2 ]] || fail "no email should be a usage error"
run a@b.c d@e.f >/dev/null 2>&1; [[ $? -eq 2 ]] || fail "two emails should be a usage error"
set -e
[[ $(wc -l < "$FAKE_DOCKER_LOG") -eq 1 ]] || fail "usage errors must not run docker"
echo "reset-two-factor-test: ok"
