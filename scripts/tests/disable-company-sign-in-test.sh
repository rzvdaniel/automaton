#!/usr/bin/env bash
# disable-company-sign-in.sh with a fake docker: runs the command once, prints its result, never prints a secret.
#   scripts/tests/disable-company-sign-in-test.sh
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
echo "Company sign-in is off."
exit "${FAKE_DOCKER_EXIT:-0}"
SH
chmod +x "$bin/docker"
export FAKE_DOCKER_LOG=$work/docker.log PATH=$bin:$PATH
run() { bash "$repo/docker/install/disable-company-sign-in.sh" "$@" --install-dir "$install"; }


out=$(run 2>&1) || fail "script failed"
[[ $(wc -l < "$FAKE_DOCKER_LOG") -eq 1 ]] || fail "docker ran $(wc -l < "$FAKE_DOCKER_LOG") times"
grep -q 'exec -T api dotnet Automaton.Api.dll disable-company-sign-in$' "$FAKE_DOCKER_LOG" || fail "wrong command: $(cat "$FAKE_DOCKER_LOG")"
[[ $out == *"Company sign-in is off"* ]] || fail "result not printed: $out"
for secret in hunter2-secret db-secret-value; do
    [[ $out != *"$secret"* ]] || fail "secret printed"
done

: > "$FAKE_DOCKER_LOG"
set +e
FAKE_DOCKER_EXIT=1 run >/dev/null 2>&1; [[ $? -eq 1 ]] || fail "failure status not passed on"
run extra >/dev/null 2>&1; [[ $? -eq 2 ]] || fail "an argument should be a usage error"
set -e
[[ $(wc -l < "$FAKE_DOCKER_LOG") -eq 1 ]] || fail "usage errors must not run docker"
echo "disable-company-sign-in-test: ok"
