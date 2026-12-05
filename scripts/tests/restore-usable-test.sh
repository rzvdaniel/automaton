#!/usr/bin/env bash
# restore-usable.sh passes when sign-in and the Runner work, and fails when either does not (automaton#1912).
set -euo pipefail
tool="$(cd "$(dirname "$0")/../ci" && pwd)/restore-usable.sh"
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
mkdir "$work/bin"; printf 'pw' > "$work/pw"
cat > "$work/bin/automaton" <<'STUB'
#!/usr/bin/env bash
case "$1" in
    login) cat >/dev/null; [[ "${STUB_LOGIN:-ok}" == ok ]] ;;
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
echo 'restore-usable: sign-in and Runner each pass, and each failure fails'
