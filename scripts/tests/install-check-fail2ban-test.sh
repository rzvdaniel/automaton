#!/usr/bin/env bash
# Tests for the install check's fail2ban handling (#2092): the runner is allowlisted before the scans, the
# destructive checks prove both web jails ban the runner while its allowlist entry is lifted, and the documented thresholds match jail.conf.in.
#   bash scripts/tests/install-check-fail2ban-test.sh
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
script="$repo/scripts/ci/release-install-check.sh"
destructive="$repo/scripts/ci/destructive-checks.sh"
jail="$repo/docker/install/fail2ban/jail.conf.in"
docs="$repo/docs/maintainers/fail2ban.md"
fail_test() { echo "FAIL: $*" >&2; exit 1; }

# 1. scan() allowlists the runner before release-scan.sh runs; fullscan does too, before release-full-scan.sh.
allow_pos=$(awk '/^scan\(\) \{/{f=1} f && /allowlist_runner/{print NR; exit}' "$script")
scan_pos=$(awk '/^scan\(\) \{/{f=1} f && /release-scan\.sh/{print NR; exit}' "$script")
[[ -n "$allow_pos" && -n "$scan_pos" && "$allow_pos" -lt "$scan_pos" ]] \
    || fail_test 'scan() must call allowlist_runner before release-scan.sh'
full_block=$(sed -n '/if \[\[ "\$mode" == fullscan \]\]; then/,/summary .- full scan: passed./p' "$script")
[[ -n "$full_block" ]] || fail_test 'the fullscan block is missing'
allow_full=$(grep -n 'allowlist_runner' <<< "$full_block" | head -n1 | cut -d: -f1)
scan_full=$(grep -n 'release-full-scan.sh' <<< "$full_block" | head -n1 | cut -d: -f1)
[[ -n "$allow_full" && -n "$scan_full" && "$allow_full" -lt "$scan_full" ]] \
    || fail_test 'fullscan must call allowlist_runner before release-full-scan.sh'
[[ $(grep -c 'allowlist_runner' "$script") == 4 ]] \
    || fail_test 'allowlist_runner must appear exactly 4 times (definition, scan(), fullscan, destructive)'

# 2. The allowlist lands in jail.local [DEFAULT] ignoreip, reloads fail2ban, verifies, and fails the run when it cannot.
allow=$(sed -n '/^# fail2ban-allowlist:begin/,/^# fail2ban-allowlist:end/p' "$script")
[[ -n "$allow" ]] || fail_test 'the fail2ban-allowlist block is missing'
for needle in 'jail.local' 'ignoreip' 'fail2ban-client reload' 'fail2ban-client get' 'could not allowlist'; do
    grep -qF "$needle" <<< "$allow" || fail_test "allowlist_runner must mention $needle"
done

ping_pos=$(grep -n 'fail2ban-client ping' <<< "$allow" | head -n1 | cut -d: -f1)
reload_pos=$(grep -n 'fail2ban-client reload' <<< "$allow" | head -n1 | cut -d: -f1)
[[ -n "$ping_pos" && -n "$reload_pos" && "$ping_pos" -lt "$reload_pos" ]] \
    || fail_test 'allowlist_runner must wait for fail2ban-client ping before reload'
grep -qF 'did not answer ping' <<< "$allow" || fail_test 'the ping wait must be bounded with a clear error'

# 3. The --target steps never touch fail2ban on someone else's server.
target_scan=$(grep -A4 '^            scan)' "$script" | tr '\n' ' ')
[[ "$target_scan" != *fail2ban* && "$target_scan" != *allowlist_runner* ]] \
    || fail_test 'the --target scan step must never touch fail2ban'

# 4. Destructive check #1761: both jails ban the runner while its allowlist entry is lifted, and unban it.
for needle in 'runner_ignored' 'automaton-scanner' 'automaton-signin' 'attack traffic from outside'; do
    grep -qF "$needle" "$destructive" || fail_test "destructive-checks.sh #1761 must mention $needle"
done
grep -q 'banned_ip="$test_ip"' "$destructive" || fail_test 'the ban target must be the logged test address'
! grep -q 'banned_ip="$my_ip"\|banned_ip="$logged_ip"' "$destructive" \
    || fail_test 'the ban target must never be the runner address'
for needle in 'wait_ban automaton-scanner' 'wait_ban automaton-signin' 'set automaton-scanner unbanip' \
    'set automaton-signin unbanip' 'runner allowlisted' 'usable: $test_ip_usable'; do
    grep -qF "$needle" "$destructive" || fail_test "destructive-checks.sh #1761 must mention $needle"
done

# 5. The documented thresholds match jail.conf.in (the docs-check for #2092).
check_jail() { # $1 jail $2 maxretry $3 findtime $4 bantime
    local section max find ban
    section=$(awk "/^\\[$1\\]/{f=1;next} /^\\[/{f=0} f" "$jail")
    max=$(sed -n 's/^maxretry = //p' <<< "$section")
    find=$(sed -n 's/^findtime = //p' <<< "$section")
    ban=$(sed -n 's/^bantime = //p' <<< "$section" | head -n1)
    [[ "$max" == "$2" && "$find" == "$3" && "$ban" == "$4" ]] \
        || fail_test "jail.conf.in [$1] must be maxretry=$2 findtime=$3 bantime=$4"
    grep -qF "| $1 | $2 | $3 | $4 |" "$docs" \
        || fail_test "docs/maintainers/fail2ban.md must document [$1] as $2/$3/$4"
}
check_jail automaton-scanner 20 60 1h
check_jail automaton-signin 10 600 1h

echo 'install-check-fail2ban-test: ok'
