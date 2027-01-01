#!/usr/bin/env bash
# The new-user check keeps the server keys from the AI, always deletes its server, and only its own.
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
workflow="$repo/.github/workflows/new-user-check.yml"
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
fail_test() { echo "FAIL: $*" >&2; exit 1; }
part() { awk -v n="      - name: $1" '$0==n{p=1;print;next} /^      - /{p=0} p' "$workflow"; }

grep -qF "cron: '0 2 * * 3'" "$workflow" && grep -q '^  workflow_dispatch:' "$workflow" || fail_test 'it must start every Wednesday and by hand'
[[ $(part 'Let the newcomer install Automaton') == *CLAUDE_CODE_OAUTH_TOKEN* ]] || fail_test 'the newcomer step is missing'
[[ $(part 'Let the newcomer install Automaton') != *@(HCLOUD_TOKEN|CLOUDFLARE|GH_TOKEN|github.token)* ]] || fail_test 'the newcomer must not get a server or GitHub key'
! sed -n '/^  newcomer:/,/^    steps:/p' "$workflow" | grep -q 'secrets\.' || fail_test 'no secret may be set for the whole job'
[[ $(part 'Delete the server') == *'if: always()'* ]] || fail_test 'the server must be deleted after a failure too'
[[ $(part 'Drop lines with secrets') == *reset-password* ]] || fail_test 'a sign-in link in the report must not be published'

cat > "$work/hcloud" <<'MOCK'
#!/usr/bin/env bash
echo "hcloud $*" >> "$LOG"
case "$1 $2" in "server list") echo '[{"id":7}]' ;; "ssh-key list") echo '[{"id":8,"name":"automaton-ci-5-newuser"},{"id":9,"name":"automaton-ci-6-newuser"}]' ;; esac
MOCK
cat > "$work/curl" <<'MOCK'
#!/usr/bin/env bash
echo "curl $*" >> "$LOG"
case "$*" in *zones\?name*) echo '{"result":[{"id":"z"}]}' ;; *dns_records\?*) echo '{"result":[{"id":"r1"}]}' ;; *http_code*) printf %s "$APP" ;; esac
MOCK
chmod +x "$work/hcloud" "$work/curl"
export PATH="$work:$PATH" LOG="$work/log" STATE="$work/state" RUN_ID=5 CLOUDFLARE_DNS_TOKEN=x
run() { bash "$repo/scripts/ci/new-user-check.sh" "$@"; }
printf 'ip=192.0.2.1\ndomain=nu5.automatontest.fyi\n' > "$STATE"

run delete
grep -q 'server list -l automaton-ci=true,run=5,part=newuser' "$LOG" && grep -qx 'hcloud server delete 7' "$LOG" || fail_test 'the server of this run must be deleted'
grep -qx 'hcloud ssh-key delete 8' "$LOG" && ! grep -q 'ssh-key delete 9' "$LOG" || fail_test 'only the SSH key of this run may be deleted'
grep -q 'dns_records?type=A&content=192.0.2.1' "$LOG" && grep -q -- '-X DELETE .*/dns_records/r1' "$LOG" || fail_test 'the DNS records of this server must be deleted'
mv "$STATE" "$work/kept"; : > "$LOG"; run delete; mv "$work/kept" "$STATE"
grep -qx 'hcloud server delete 7' "$LOG" && ! grep -q curl "$LOG" || fail_test 'without an address the server goes, and no DNS record is touched'

mkdir "$work/r"
! APP=200 run check "$work/r" 2>/dev/null || fail_test 'a run without a report must fail'
echo 'It runs at https://hello.apps.nu5.automatontest.fyi/' > "$work/r/report.md"
APP=200 run check "$work/r" >/dev/null || fail_test 'an app that answers must pass'
! APP=502 run check "$work/r" 2>/dev/null || fail_test 'an app that does not answer must fail'
echo 'It runs at https://hello.apps.example.com/' > "$work/r/report.md"
! APP=200 run check "$work/r" 2>/dev/null || fail_test 'an app on another server does not count'
echo ok
