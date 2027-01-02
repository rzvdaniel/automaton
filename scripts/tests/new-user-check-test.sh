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
[[ $(sed -n '/^  newcomer:/,/^  delete:/p' "$workflow") != *'new-user-check.sh delete'* ]] || fail_test 'the keys that delete servers may not be used where the AI ran'
[[ $(part 'Create the newcomer') == *'chmod o-w'* && $(part 'Collect the report') == *'sudo -u newcomer'* ]] || fail_test 'the AI may not plant programs or name a file to publish'
! sed '/^    steps:/q' "$workflow" | grep -q 'secrets\.' || fail_test 'no secret may be set for the whole workflow or job'
sed -n '/^  delete:/,/^    steps:/p' "$workflow" | grep -q 'if: always()' || fail_test 'the server must be deleted after a failure too'
[[ $(part 'Drop lines with secrets') == *'new-user-check.sh clean'* ]] || fail_test 'the report must be cleaned before it is published'

cat > "$work/hcloud" <<'MOCK'
#!/usr/bin/env bash
echo "hcloud $*" >> "$LOG"
case "$1 $2" in "server list") echo '[{"id":7}]' ;; "ssh-key list") echo '[{"id":8,"name":"automaton-ci-5-newuser"},{"id":9,"name":"automaton-ci-6-newuser"}]' ;; esac
MOCK
cat > "$work/curl" <<'MOCK'
#!/usr/bin/env bash
echo "curl $*" >> "$LOG"
case "$*" in *zones\?name*) echo '{"result":[{"id":"z"}]}' ;; *dns_records\?*) echo '{"result":[{"id":"r1","name":"api.nu5.automatontest.fyi"},{"id":"r2","name":"api.nu55.automatontest.fyi"}]}' ;; *http_code*) printf %s "$APP" ;; esac
MOCK
chmod +x "$work/hcloud" "$work/curl"
export PATH="$work:$PATH" LOG="$work/log" RUN_ID=5 CLOUDFLARE_DNS_TOKEN=secret-x
run() { bash "$repo/scripts/ci/new-user-check.sh" "$@"; }

run delete
grep -q 'server list -l automaton-ci=true,run=5,part=newuser' "$LOG" && grep -qx 'hcloud server delete 7' "$LOG" || fail_test 'the server of this run must be deleted'
grep -qx 'hcloud ssh-key delete 8' "$LOG" && ! grep -q 'ssh-key delete 9' "$LOG" || fail_test 'only the SSH key of this run may be deleted'
grep -q -- '-X DELETE .*/dns_records/r1' "$LOG" && ! grep -q 'dns_records/r2' "$LOG" || fail_test 'only the DNS records of this run may be deleted'
! grep -q secret-x "$LOG" || fail_test 'the Cloudflare key may not be on a command line, where every user can read it'

mkdir "$work/r"
! APP=200 run check "$work/r" 2>/dev/null || fail_test 'a run without a report must fail'
echo 'It runs at https://hello.apps.nu5.automatontest.fyi/' > "$work/r/report.md"
APP=200 run check "$work/r" >/dev/null || fail_test 'an app that answers must pass'
! APP=502 run check "$work/r" 2>/dev/null || fail_test 'an app that does not answer must fail'
echo 'It runs at https://hello.apps.example.com/' > "$work/r/report.md"
! APP=200 run check "$work/r" 2>/dev/null || fail_test 'an app on another server does not count'

# The first line is from the report of 2027-01-02: what the AI says about passwords is the point of the report.
cat > "$work/r/report.md" <<'REPORT'
1. **Signing in the CLI.** The agent is expected to know the password. I set a temporary one. The password was not kept.
see https://studio.example.com/reset-password#email=a&code=Qx
Password: hunter
the password is Xy7abc
| Token | `abc` |
my key tok-claude
REPORT
CLAUDE_CODE_OAUTH_TOKEN=tok-claude run clean "$work/r"
grep -q 'password was not kept' "$work/r/report.md" || fail_test 'a sentence about passwords must stay'
[[ $(grep -c 'line removed' "$work/r/report.md") == 5 && $(wc -l < "$work/r/report.md") == 6 ]] || fail_test 'each line with a secret is replaced by a marker'
echo ok
