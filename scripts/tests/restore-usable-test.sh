#!/usr/bin/env bash
# restore-usable.sh passes when sign-in and the Runner work, and fails when either does not (automaton#1912).
set -euo pipefail
tool="$(cd "$(dirname "$0")/../ci" && pwd)/restore-usable.sh"
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
mkdir "$work/bin"; printf 'pw' > "$work/pw"
cat > "$work/bin/automaton" <<'STUB'
#!/usr/bin/env bash
case "$1" in
    login) cat >/dev/null
        [[ "${STUB_LOGIN:-ok}" == challenge ]] && { echo "Error: Sign-in did not return an access token." >&2; exit 1; }
        [[ "${STUB_LOGIN:-ok}" == ok ]] ;;
    whoami) echo "Signed in as admin@example.test" ;;
    runners) if [[ -n "${2:-}" ]]; then [[ "${STUB_RUNNER:-ok}" == ok ]]; else echo "drill  ${STUB_STATE:-connected}"; fi ;;
esac
STUB
chmod +x "$work/bin/automaton"
run() { HOME="$work" PATH="$work/bin:$PATH" WAIT_ATTEMPTS=2 WAIT_SECONDS=0 bash "$tool" "$@" >/dev/null 2>&1; }
expect() { local want=$1; shift; local rc=0; "$@" || rc=$?; [[ "$want" == pass && $rc == 0 || "$want" == fail && $rc != 0 ]] || { echo "FAIL: expected $want: $*" >&2; exit 1; }; }

expect pass run sign-in https://api.test admin@example.test "$work/pw"
STUB_LOGIN=bad expect fail env STUB_LOGIN=bad HOME="$work" PATH="$work/bin:$PATH" bash "$tool" sign-in https://api.test admin@example.test "$work/pw"
expect fail run sign-in https://api.test other@example.test "$work/pw"
expect pass run runner drill
expect fail env STUB_STATE=offline HOME="$work" PATH="$work/bin:$PATH" WAIT_ATTEMPTS=2 WAIT_SECONDS=0 bash "$tool" runner drill
expect fail env STUB_RUNNER=bad HOME="$work" PATH="$work/bin:$PATH" bash "$tool" runner drill
said=$(STUB_LOGIN=challenge HOME="$work" PATH="$work/bin:$PATH" bash "$tool" sign-in https://api.test admin@example.test "$work/pw" 2>&1) && { echo 'FAIL: a challenged sign-in passed' >&2; exit 1; }
[[ "$said" == *'second factor was requested'* && "$said" != *admin@example.test* ]] || { echo "FAIL: challenge message: $said" >&2; exit 1; }
said=$(STUB_LOGIN=bad HOME="$work" PATH="$work/bin:$PATH" bash "$tool" sign-in https://api.test admin@example.test "$work/pw" 2>&1) || true
[[ "$said" != *'second factor'* ]] || { echo 'FAIL: a refused sign-in blamed a second factor' >&2; exit 1; }

cat > "$work/bin/docker" <<'STUB'
#!/usr/bin/env bash
case "${STUB_SECRETS:-all}" in
    all) echo 'two-factor secrets readable: 2 of 2' ;;
    some) echo 'two-factor secrets readable: 1 of 2'; exit 1 ;;
    old) echo 'Now listening on: http://[::]:8080'; exit 1 ;;
esac
STUB
chmod +x "$work/bin/docker"
secrets() { STUB_SECRETS=$1 HOME="$work" PATH="$work/bin:$PATH" INSTALL_DIR="$work" SECRETS_TIMEOUT=5 bash "$tool" two-factor-secrets 2>&1; }
[[ "$(secrets all)" == 'two-factor secrets readable: 2 of 2' ]] || { echo 'FAIL: readable secrets not reported' >&2; exit 1; }
said=$(secrets some) && { echo 'FAIL: unreadable secrets passed' >&2; exit 1; }
[[ "$said" == *'1 of 2'* ]] || { echo "FAIL: failure has no count: $said" >&2; exit 1; }
said=$(secrets old) || { echo 'FAIL: a release without the command was failed' >&2; exit 1; }
[[ "$said" == skipped:* ]] || { echo "FAIL: no skip note: $said" >&2; exit 1; }
grep -qF 'two-factor-secrets' "$(dirname "$tool")/restore-drill.sh" || { echo 'FAIL: the drill does not run the secret check' >&2; exit 1; }
[[ $(grep -n 'two-factor-secrets' "$(dirname "$tool")/restore-drill.sh" | head -1 | cut -d: -f1) -lt $(grep -n 'prepare-sql' "$(dirname "$tool")/restore-drill.sh" | head -1 | cut -d: -f1) ]] || { echo 'FAIL: the check runs after the two-factor record is removed' >&2; exit 1; }

sql=$(bash "$tool" prepare-sql admin@example.test AAAAhash=)
snapshot=$(grep -rl 'ToTable("UserTwoFactors"' "$(dirname "$tool")/../../src/Automaton.Infrastructure" | head -1)
[[ -n "$snapshot" ]] || { echo 'FAIL: the model has no UserTwoFactors table' >&2; exit 1; }
for table in UserTwoFactors TwoFactorRecoveryCodes; do
    grep -qF "ToTable(\"$table\"" "$snapshot" || { echo "FAIL: the model has no $table table" >&2; exit 1; }
    grep -qF "delete from \"$table\" where \"UserId\" in (select \"Id\" from \"AspNetUsers\" where \"Email\" = 'admin@example.test');" <<< "$sql" || { echo "FAIL: $table rows of that account are not removed" >&2; exit 1; }
done
grep -qF "\"PasswordHash\" = 'AAAAhash='" <<< "$sql" || { echo 'FAIL: the password hash is not set' >&2; exit 1; }
[[ "$sql" == '\set ON_ERROR_STOP on'* ]] || { echo 'FAIL: a failing statement would be ignored' >&2; exit 1; }

echo 'restore-usable: sign-in and Runner each pass, and each failure fails'
