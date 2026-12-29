#!/usr/bin/env bash
# Unit tests for wait_install_lock and restore_failure_message in scripts/ci/release-install-check.sh.
#   bash scripts/tests/release-install-check-test.sh
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail_test() { echo "FAIL: $*" >&2; exit 1; }

source <(sed -n '/^# restore-wait:begin/,/^# restore-wait:end/p' "$repo/scripts/ci/release-install-check.sh")

on_failure_calls=0
last_fail=''
on_failure() { on_failure_calls=$((on_failure_calls + 1)); }
fail() { last_fail="$*"; return 1; }

# 1. Real flock held briefly, then released: wait_install_lock polls and succeeds.
lock="$work/install.lock"
remote() { bash -c "${1//\/run\/lock\/automaton-install.lock/$lock}"; }
(
    exec 9>"$lock"
    flock -x 9
    sleep 0.4
) &
holder=$!
sleep 0.1
INSTALL_LOCK_WAIT_SECONDS=5 INSTALL_LOCK_POLL_SECONDS=0.1 wait_install_lock || fail_test "wait_install_lock failed after lock release: $last_fail"
wait "$holder"
[[ "$on_failure_calls" -eq 0 ]] || fail_test 'on_failure should not be called when lock releases'

# 2. Real flock held past deadline: wait_install_lock times out with lock-specific message.
(
    exec 9>"$lock"
    flock -x 9
    sleep 3
) &
holder=$!
sleep 0.1
on_failure_calls=0
last_fail=''
if INSTALL_LOCK_WAIT_SECONDS=1 INSTALL_LOCK_POLL_SECONDS=0.2 wait_install_lock; then
    kill "$holder" 2>/dev/null || true
    fail_test 'expected wait_install_lock to time out while lock was held'
fi
kill "$holder" 2>/dev/null || true
wait "$holder" 2>/dev/null || true
[[ "$on_failure_calls" -eq 1 ]] || fail_test "expected 1 on_failure call, got $on_failure_calls"
[[ "$last_fail" == *"First-boot install did not finish and release /run/lock/automaton-install.lock within 1s"* ]] \
    || fail_test "unexpected lock timeout message: $last_fail"

# 3. SSH failure past deadline: timeout message reports SSH/command exit code, not lock held.
remote() { return 255; }
on_failure_calls=0
last_fail=''
if INSTALL_LOCK_WAIT_SECONDS=1 INSTALL_LOCK_POLL_SECONDS=0.2 wait_install_lock; then
    fail_test 'expected wait_install_lock to fail on SSH error'
fi
[[ "$last_fail" == *"Could not check /run/lock/automaton-install.lock via SSH within 1s (last exit 255)"* ]] \
    || fail_test "unexpected SSH timeout message: $last_fail"

# 4. restore_failure_message names the real cause.
printf 'Another installation, update or restore is running.\n' > "$work/lock.log"
msg=$(restore_failure_message "$work/lock.log")
[[ "$msg" == *'holding /run/lock/automaton-install.lock'* && "$msg" != *key* ]] \
    || fail_test "unexpected lock failure message: $msg"

printf 'age: error: no identity matched any of the recipients\n' > "$work/key.log"
msg=$(restore_failure_message "$work/key.log")
[[ "$msg" == *'decryption failed'* && "$msg" == *key* ]] \
    || fail_test "unexpected decryption failure message: $msg"

printf 'Archive or key file not found.\n' > "$work/missing.log"
msg=$(restore_failure_message "$work/missing.log")
[[ "$msg" == *'not found'* && "$msg" != *decryption* ]] \
    || fail_test "unexpected missing-file message: $msg"

printf 'pg_restore: error: could not execute query\n' > "$work/other.log"
msg=$(restore_failure_message "$work/other.log")
[[ "$msg" == *'did not finish'* && "$msg" != *key* && "$msg" != *decryption* ]] \
    || fail_test "unexpected generic failure message: $msg"

echo 'release-install-check-test: restore-wait ok'

# After a restore the check wants a listed backup that carries the safety marker.
source <(sed -n '/^# safety-backup:begin/,/^# safety-backup:end/p' "$repo/scripts/ci/release-install-check.sh")
server="$work/server"
mkdir -p "$server/backups/nightly/automaton-20261201T030000Z" "$server/backups/nightly/automaton-20261202T030000Z"
echo 'echo automaton-20261202T030000Z; echo automaton-20261201T030000Z' > "$server/backup.sh"
[[ -z "$(listed_safety_backups "$server")" ]] || { echo 'a backup without the marker must not count'; exit 1; }
touch "$server/backups/nightly/automaton-20261201T030000Z/safety"
[[ "$(listed_safety_backups "$server")" == automaton-20261201T030000Z ]] || { echo 'the marked backup must be reported'; exit 1; }
echo 'exit 1' > "$server/backup.sh"
if listed_safety_backups "$server"; then echo 'a failing --list must fail the check'; exit 1; fi
echo 'release-install-check-test: safety backup ok'

# Restore runs at full depth and in mode restore, not in a quick release check.
source <(sed -n '/^# restore-depth:begin/,/^# restore-depth:end/p' "$repo/scripts/ci/release-install-check.sh")
( depth_is_full() { false; }; mode=all; ! with_restore ) || { echo 'quick run must skip restore'; exit 1; }
( depth_is_full() { true; }; mode=all; with_restore ) || { echo 'full run must restore'; exit 1; }
body=$(sed -n '/^check_runner_backup() {/,/^}/p' "$repo/scripts/ci/release-install-check.sh")
[[ "$body" == *'step_selected restorecheck || return 0'* && "$body" != *with_restore* ]] || { echo 'the Runner backup step must run at quick depth'; exit 1; }
[[ "$body" == *'Runner backup step took'* ]] || { echo 'the Runner backup summary must show the duration'; exit 1; }
( depth_is_full() { false; }; mode=restore; with_restore ) || { echo 'mode restore must restore'; exit 1; }
( depth_is_full() { false; }; mode=all; RESTORE_WRONG_KEY=1; with_restore ) || { echo 'a wrong-key run must restore'; exit 1; }
echo 'release-install-check-test: restore depth ok'

# 5. Step selection (--only / --target).
source <(sed -n '/^# step-selection:begin/,/^# step-selection:end/p' "$repo/scripts/ci/release-install-check.sh")

# Valid --only with --target normalizes the domain and selects only requested steps.
last_fail=''
parse_step_selection 'smoke,schedules,secrets' 'https://studio.runner-01.automaton.monster/' \
    || fail_test "valid --only/--target failed: $last_fail"
[[ "$TARGET_DOMAIN" == 'runner-01.automaton.monster' ]] \
    || fail_test "expected normalized target runner-01.automaton.monster, got '$TARGET_DOMAIN'"
step_selected smoke || fail_test 'expected smoke to be selected'
step_selected schedules || fail_test 'expected schedules to be selected'
step_selected secrets || fail_test 'expected secrets to be selected'
if step_selected scan; then fail_test 'expected scan not to be selected'; fi

# Unknown step name fails.
last_fail=''
if parse_step_selection 'smoke,notastep' 'runner-01.automaton.monster'; then
    fail_test 'expected unknown step name to fail'
fi
[[ "$last_fail" == *"Unknown step 'notastep'"* ]] \
    || fail_test "unexpected unknown-step message: $last_fail"

# restore is refused with --target.
last_fail=''
if parse_step_selection 'restore' 'runner-01.automaton.monster'; then
    fail_test 'expected restore with --target to be refused'
fi
[[ "$last_fail" == *"Step 'restore' is refused with --target"* ]] \
    || fail_test "unexpected restore-with-target message: $last_fail"

# restore combined with another step is still refused with --target.
last_fail=''
if parse_step_selection 'smoke,restore' 'runner-01.automaton.monster'; then
    fail_test 'expected smoke,restore with --target to be refused'
fi
[[ "$last_fail" == *"Step 'restore' is refused with --target"* ]] \
    || fail_test "unexpected smoke,restore-with-target message: $last_fail"

# install and upgrade are also refused with --target.
for forbidden in install upgrade; do
    last_fail=''
    if parse_step_selection "$forbidden" 'runner-01.automaton.monster'; then
        fail_test "expected $forbidden with --target to be refused"
    fi
    [[ "$last_fail" == *"Step '$forbidden' is refused with --target"* ]] \
        || fail_test "unexpected $forbidden-with-target message: $last_fail"
done

# --target without --only fails.
last_fail=''
if parse_step_selection '' 'runner-01.automaton.monster'; then
    fail_test 'expected --target without --only to fail'
fi
[[ "$last_fail" == *'--target requires --only'* ]] \
    || fail_test "unexpected target-without-only message: $last_fail"

# Uppercase URL/host normalization strips scheme and studio. prefix after lowercasing.
[[ "$(normalize_target 'HTTPS://STUDIO.RUNNER-01.AUTOMATON.MONSTER/')" == 'runner-01.automaton.monster' ]] \
    || fail_test "expected normalized uppercase target runner-01.automaton.monster, got '$(normalize_target 'HTTPS://STUDIO.RUNNER-01.AUTOMATON.MONSTER/')'"

# --only without --target fails.
last_fail=''
if parse_step_selection 'smoke' ''; then
    fail_test 'expected --only without --target to fail'
fi
[[ "$last_fail" == *'--only requires --target'* ]] \
    || fail_test "unexpected only-without-target message: $last_fail"

# After an update: a side-by-side one must have no failed request; a replaced API is accepted only for a reason that lies in the release (#2789).
(
    source <(sed -n '/^# update-probe:begin/,/^# update-probe:end/p' "$repo/scripts/ci/release-install-check.sh")
    probe_tool="$repo/scripts/ci/availability-probe.py"
    probe_file="$work/probe.log"
    remote() { printf '%s\n' "$update_log"; }
    summary() { said+="$*"$'\n'; }
    probe_report() { :; }
    check_update() { said='' last_fail=''; require_no_failed_requests; }
    answers() { local name i; for name in api store studio private-app; do for i in $(seq 1 20); do echo "$((i * 1000)) $name 200"; done; done > "$probe_file"; }

    update_log='Starting the new API next to the running one.'
    answers
    check_update || fail_test "a quiet update failed: $last_fail"
    [[ "$said" == *'answered every request'* ]] || fail_test "unexpected summary: $said"
    echo '21000 private-app 502' >> "$probe_file"
    if check_update; then fail_test 'a failed request of the private app was accepted'; fi
    [[ "$last_fail" == *'private-app failed 1 request(s)'* ]] || fail_test "unexpected message: $last_fail"
    answers; sed -i '/private-app/d' "$probe_file"
    if check_update; then fail_test 'a private app that was not asked was accepted'; fi

    answers; probe_died=true
    if check_update; then fail_test 'a probe that stopped early was accepted'; fi
    probe_phase=test; sleep 0.01 & probe_pid=$!; wait "$probe_pid"; probe_died=false; probe_stop
    $probe_died || fail_test 'probe_stop did not notice that the probe was gone'
    probe_died=false

    : > "$probe_file"
    for reason in 'the release can only run next to 0.2.300 or newer' 'the release does not name a version it can run next to' 'postgres changes too'; do
        update_log="Replacing the API; it is away for a moment ($reason)."
        check_update || fail_test "refused: $reason"
        [[ "$said" == *"$reason"* ]] || fail_test "the reason is not in the summary: $said"
    done
    for update_log in '' 'Replacing the API; it is away for a moment (API_SIDE_BY_SIDE=false is set).' \
        'Replacing the API; it is away for a moment (only 200 MB of memory is free, 600 MB is needed).' \
        'Replacing the API; it is away for a moment (an app is reached through the API).'; do
        if check_update; then fail_test "accepted: $update_log"; fi
        [[ "$last_fail" == *'did not run side by side'* ]] || fail_test "unexpected message: $last_fail"
    done
)

# CLI invocation checks: unknown step, restore-with-target, empty flags, conflicting modes, and missing probes exit non-zero.
out=$(bash "$repo/scripts/ci/release-install-check.sh" --only bogus --target runner-01.automaton.monster 2>&1) && \
    fail_test 'expected CLI --only bogus to exit non-zero'
[[ "$out" == *"Unknown step 'bogus'"* ]] || fail_test "unexpected CLI unknown-step output: $out"

out=$(bash "$repo/scripts/ci/release-install-check.sh" --only restore --target runner-01.automaton.monster 2>&1) && \
    fail_test 'expected CLI --only restore --target to exit non-zero'
[[ "$out" == *"Step 'restore' is refused with --target"* ]] || fail_test "unexpected CLI restore-with-target output: $out"

out=$(bash "$repo/scripts/ci/release-install-check.sh" --only restore --target '' 2>&1) && \
    fail_test 'expected CLI --target "" to exit non-zero'
[[ "$out" == *'Empty --target value'* ]] || fail_test "unexpected CLI empty-target output: $out"

out=$(bash "$repo/scripts/ci/release-install-check.sh" --only '' --target runner-01.automaton.monster 2>&1) && \
    fail_test 'expected CLI --only "" to exit non-zero'
[[ "$out" == *'--only requires at least one step name'* ]] || fail_test "unexpected CLI empty-only output: $out"

out=$(bash "$repo/scripts/ci/release-install-check.sh" sweep --only smoke --target runner-01.automaton.monster 2>&1) && \
    fail_test 'expected CLI sweep with --target to exit non-zero'
[[ "$out" == *"Cannot combine mode 'sweep' with --target"* ]] || fail_test "unexpected CLI sweep-with-target output: $out"

out=$(bash "$repo/scripts/ci/release-install-check.sh" --only upgrade 2>&1) && \
    fail_test 'expected CLI --only without --target to exit non-zero'
[[ "$out" == *'--only requires --target'* ]] || fail_test "unexpected CLI only-without-target output: $out"

out=$(bash "$repo/scripts/ci/release-install-check.sh" --only schedules --target runner-01.automaton.monster 2>&1) && \
    fail_test 'expected CLI missing probe script to exit non-zero'
[[ "$out" == *'probe script scripts/ci/probes/schedules.sh not found'* ]] || fail_test "unexpected CLI missing-probe output: $out"

# 5. report-install-check-failure.sh files one lesson issue on board 17 Inbox and comments without duplicating.
mock_dir="$work/mock-gh"
mkdir -p "$mock_dir"
state_file="$mock_dir/issues.json"
board_log="$mock_dir/board.log"
comment_log="$mock_dir/comments.log"
echo '[]' > "$state_file"
: > "$board_log"
: > "$comment_log"

cat > "$mock_dir/gh" <<'MOCKGH'
#!/usr/bin/env bash
set -euo pipefail
case "$1 ${2:-}" in
  "issue list")
    cat "$MOCK_STATE"
    ;;
  "issue create")
    title='' body_file='' label=''
    shift 2
    while [[ $# -gt 0 ]]; do
      case "$1" in
        --title) title=$2; shift 2 ;;
        --body-file) body_file=$2; shift 2 ;;
        --label) label=$2; shift 2 ;;
        *) shift ;;
      esac
    done
    python3 - "$MOCK_STATE" "$title" "$body_file" "$label" <<'PY'
import json, sys
state_path, title, body_file, label = sys.argv[1:5]
data = json.load(open(state_path))
num = 100 + len(data)
url = f"https://github.com/rzvdaniel/automaton/issues/{num}"
body = open(body_file).read()
data.append({"number": num, "title": title, "url": url, "labels": [{"name": label}], "author": {"login": "rzvdaniel-bot"}, "body": body})
json.dump(data, open(state_path, "w"))
print(url)
PY
    ;;
  "issue comment")
    num=$3; shift 3
    body_file=''
    while [[ $# -gt 0 ]]; do
      case "$1" in
        --body-file) body_file=$2; shift 2 ;;
        *) shift ;;
      esac
    done
    printf 'ISSUE=%s\n' "$num" >> "$MOCK_COMMENTS"
    cat "$body_file" >> "$MOCK_COMMENTS"
    ;;
  "project item-add")
    echo "item-add $*" >> "$MOCK_BOARD_LOG"
    ;;
  "project item-list")
    echo "1"
    ;;
  *)
    ;;
esac
MOCKGH
chmod +x "$mock_dir/gh"

cat > "$mock_dir/board.sh" <<'MOCKBOARD'
#!/usr/bin/env bash
echo "board $*" >> "$MOCK_BOARD_LOG"
MOCKBOARD
chmod +x "$mock_dir/board.sh"

MOCK_STATE="$state_file" MOCK_BOARD_LOG="$board_log" MOCK_COMMENTS="$comment_log" \
  GH_BIN="$mock_dir/gh" BOARD_SCRIPT="$mock_dir/board.sh" AGENT_GH_TOKEN="fake-token" \
  REPO="rzvdaniel/automaton" VERSION="0.2.205" COMMIT_SHA="0123456789abcdef0123456789abcdef01234567" \
  RELEASE_RUN_URL="https://github.com/rzvdaniel/automaton/actions/runs/111" \
  CHECK_RUN_URL="https://github.com/rzvdaniel/automaton/actions/runs/222" \
  FAILED_STEP="Upgrade, fresh install and restore on one rebuilt server" \
  bash "$repo/scripts/ci/report-install-check-failure.sh"

count=$(python3 -c "import json; print(len(json.load(open('$state_file'))))")
[[ "$count" == 1 ]] || fail_test "expected 1 created lesson issue, got $count"
grep -q 'board move rzvdaniel/automaton 100 Inbox' "$board_log" || fail_test "expected issue 100 moved to Inbox"

MOCK_STATE="$state_file" MOCK_BOARD_LOG="$board_log" MOCK_COMMENTS="$comment_log" \
  GH_BIN="$mock_dir/gh" BOARD_SCRIPT="$mock_dir/board.sh" AGENT_GH_TOKEN="fake-token" \
  REPO="rzvdaniel/automaton" VERSION="0.2.206" COMMIT_SHA="fedcba9876543210fedcba9876543210fedcba98" \
  RELEASE_RUN_URL="https://github.com/rzvdaniel/automaton/actions/runs/333" \
  CHECK_RUN_URL="https://github.com/rzvdaniel/automaton/actions/runs/444" \
  FAILED_STEP="External scan" \
  bash "$repo/scripts/ci/report-install-check-failure.sh"

count=$(python3 -c "import json; print(len(json.load(open('$state_file'))))")
[[ "$count" == 1 ]] || fail_test "expected duplicate-free 1 issue, got $count"
grep -q 'ISSUE=100' "$comment_log" || fail_test "expected comment on existing issue 100"

# An open issue with the same title from an untrusted author is never reused: a fresh lesson issue is filed.
python3 - "$state_file" <<'PY'
import json, sys
json.dump([{"number": 999, "title": "Release candidate install check failed", "url": "https://github.com/rzvdaniel/automaton/issues/999", "labels": [{"name": "lesson"}], "author": {"login": "external-attacker"}}], open(sys.argv[1], "w"))
PY
: > "$comment_log"
MOCK_STATE="$state_file" MOCK_BOARD_LOG="$board_log" MOCK_COMMENTS="$comment_log" \
  GH_BIN="$mock_dir/gh" BOARD_SCRIPT="$mock_dir/board.sh" AGENT_GH_TOKEN="fake-token" \
  REPO="rzvdaniel/automaton" VERSION="0.2.207" COMMIT_SHA="0123456789abcdef0123456789abcdef01234567" \
  RELEASE_RUN_URL="https://github.com/rzvdaniel/automaton/actions/runs/555" \
  CHECK_RUN_URL="https://github.com/rzvdaniel/automaton/actions/runs/666" \
  FAILED_STEP="External scan" \
  bash "$repo/scripts/ci/report-install-check-failure.sh"
count=$(python3 -c "import json; print(len(json.load(open('$state_file'))))")
[[ "$count" == 2 ]] || fail_test "expected a new issue next to the untrusted one, got $count"
[[ ! -s "$comment_log" ]] || fail_test "must not comment on an untrusted author's issue"

# The candidate CLI is copied right after the first boot for every first install, also the previous release's (#2085).
boot=$(sed -n "/^step 'Wait for first boot'/,/^wait_healthy/p" "$repo/scripts/ci/release-install-check.sh")
[[ "$boot" =~ wait_ssh.*install_cli_binary.*first_from_bundle ]] || [[ $(tr '\n' ' ' <<< "$boot") =~ wait_ssh.*install_cli_binary.*first_from_bundle ]] \
  || fail_test 'install_cli_binary must run after wait_ssh and before the first_from_bundle branch'
! grep -q 'pick_cli_version\|release_has_cli' "$repo/scripts/ci/release-install-check.sh" || fail_test 'the release-picking CLI fallback should be gone'

# A backup run waits while the server reports one already running (bounded), fails at once on other refusals, never prints the token.
source <(sed -n '/^post_backup_run() {/,/^}/p' "$repo/scripts/ci/release-install-check.sh")
BACKUP_WAIT_SECONDS=0
calls_file=$(mktemp)
curl() { echo x >> "$calls_file"; if (( $(wc -l < "$calls_file") < 3 )); then printf '{"message":"A backup is already running."}\n409'; else printf '{"runners":[]}\n200'; fi; }
[[ $(post_backup_run https://api.example/run -H 'Authorization: Bearer s3cret') == '{"runners":[]}' ]] || fail_test 'expected the run to wait out a running backup'
(( $(wc -l < "$calls_file") == 3 )) || fail_test 'expected 3 posts'
rm -f "$calls_file"
curl() { printf 'forbidden\n403'; }
refused_err=$(post_backup_run https://api.example/run -H 'Authorization: Bearer s3cret' 2>&1 >/dev/null) && fail_test 'expected a 403 to fail'
[[ "$refused_err" == *'HTTP 403: forbidden'* && "$refused_err" != *s3cret* ]] || fail_test "unexpected refusal output: $refused_err"
curl() { printf 'bad\n409'; }
post_backup_run https://api.example/run >/dev/null 2>&1 && fail_test 'a 409 that is not a running backup must fail'
curl() { printf '{"message":"A backup is already running."}\n409'; }
sleep() { SECONDS=$((SECONDS + 400)); }
timeout_err=$(post_backup_run https://api.example/run 2>&1 >/dev/null) && fail_test 'expected the wait to give up'
[[ "$timeout_err" == *'HTTP 409'*'already running'* ]] || fail_test "unexpected timeout output: $timeout_err"
unset -f curl sleep
grep -c 'post_backup_run' "$repo/scripts/ci/release-install-check.sh" | grep -qx 5 || fail_test 'the backup run, app restore and drill calls must use post_backup_run'

# The storage restore picks its Web app by exact name among similar ones, and bounds each restore, naming the app and printing the Runner log.
source <(sed -n '/^app_id_by_name() {/p' "$repo/scripts/ci/release-install-check.sh")
source <(sed -n '/^post_app_restore() {/,/^}/p' "$repo/scripts/ci/release-install-check.sh")
apps='{"apps":[{"name":"CI Hello fresh install of 0.2.243","id":"a"},{"name":"CI Hello after the upgrade","id":"b"},{"name":"CI Storage Web 7","id":"c"},{"name":"CI Storage Web 77","id":"d"}]}'
[[ $(app_id_by_name 'CI Storage Web 7' "$apps") == c ]] || fail_test 'expected the exact name to win over similar apps'
[[ -z $(app_id_by_name 'CI Storage Web 8' "$apps") ]] || fail_test 'expected no match for an unknown name'
restorer_log_tail() { echo 'runner-log-line'; }
curl() { return 28; }
hang_err=$(RESTORE_WAIT_SECONDS=1 post_app_restore Web 'CI Storage Web 7' c https://api.example/r -H 'Authorization: Bearer s3cret' 2>&1 >/dev/null) && fail_test 'expected a restore that never answers to fail'
[[ "$hang_err" == *"'CI Storage Web 7' (c)"*runner-log-line* && "$hang_err" != *s3cret* ]] || fail_test "unexpected hang output: $hang_err"
curl() { printf '{"message":"no"}\n409'; }
post_app_restore Web n c https://api.example/r >/dev/null 2>&1 && fail_test 'expected 409 to fail'
curl() { printf '{}\n200'; }
post_app_restore Web n c https://api.example/r >/dev/null || fail_test 'expected 200 to pass'
unset -f curl restorer_log_tail
sed -n '/^check_storage_restore() {/,/^}/p' "$repo/scripts/ci/release-install-check.sh" | grep -q 'startswith("CI Hello")' && fail_test 'the storage restore must not pick its Web app by prefix'

source <(sed -n '/^        wrong_backup_key() {/,/^        }/p' "$repo/scripts/ci/release-install-check.sh")
for c in Q P Z R Y 9 X 8 G F 2 T V D W 0 S 3 J N 5 4 K H C E 6 M U A 7 L; do
    real="AGE-SECRET-KEY-1ABCDEF$c"
    wrong=$(wrong_backup_key "$real")
    [[ "$wrong" != "$real" ]] || fail_test "the wrong key equals the real key ending in $c"
    [[ ${#wrong} -eq ${#real} ]] || fail_test "the wrong key has another length for a key ending in $c"
done
grep -q 'wrong backup key was not rejected (HTTP \$wrong_status)' "$repo/scripts/ci/release-install-check.sh" || fail_test 'a wrong answer must print the HTTP status'
! grep -q 'rejected.*\$\(key_secret\|wrong_key\)' "$repo/scripts/ci/release-install-check.sh" || fail_test 'the failure must not print a key'

echo 'release-install-check-test: ok'
