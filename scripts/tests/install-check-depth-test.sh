#!/usr/bin/env bash
# Tests for the install check's depth switch and the nightly full run (#2090).
#   bash scripts/tests/install-check-depth-test.sh
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
script="$repo/scripts/ci/release-install-check.sh"
workflow="$repo/.github/workflows/release-install-check.yml"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail_test() { echo "FAIL: $*" >&2; exit 1; }

# 1. The switch: quick skips the scans and the destructive checks, full (the default) runs them.
source <(sed -n '/^# step-selection:begin/,/^# step-selection:end/p' "$script")
unset DEPTH
DEPTH="${DEPTH:-full}"
depth_is_full || fail_test 'the default depth must be full'
DEPTH=quick
! depth_is_full || fail_test 'quick must not be full'

# 2. The scan function and the target scan step return early on quick; the destructive checks sit inside depth_is_full.
body=$(sed -n '/^scan() {/,/^}/p' "$script")
[[ "$body" == *'step_selected scan || return 0'*'depth_is_full || return 0'* ]] || fail_test 'scan() must return early when depth is not full'
[[ $(tr '\n' ' ' <<< "$(sed -n '/^        if depth_is_full; then/,/^        fi/p' "$script")") == *"destructive-checks.sh"* ]] \
  || fail_test 'destructive-checks.sh must run only inside "if depth_is_full"'
[[ $(tr '\n' ' ' <<< "$(grep -A4 '^            scan)' "$script")") == *'depth_is_full'*'continue'* ]] || fail_test 'the --only scan step must be skipped on quick'
grep -q 'depth_is_full && command -v docker' "$script" || fail_test 'the ZAP image pull must be skipped on quick'

# 3. An unknown depth fails and quick writes the skipped parts to the step summary.
grep -q 'DEPTH must be quick or full' "$script" || fail_test 'an unknown depth must fail'
grep -q 'Depth quick: skipped \$SKIPPED_BY_DEPTH' "$script" || fail_test 'quick must list the skipped parts in the summary'
[[ "$SKIPPED_BY_DEPTH" == *ZAP*destructive* ]] || fail_test 'the skipped list must name the ZAP scans and the destructive checks'

# 4. Workflows: depth input, release dispatch is quick, both weekly crons, two parallel servers for a quick run.
grep -q "^      depth:" "$workflow" || fail_test 'workflow_dispatch input depth missing'
grep -q "options: \[quick, full\]" "$workflow" || fail_test 'depth options must be quick and full'
grep -q "cron: '17 22 \* \* 0'" "$workflow" || fail_test 'the weekly Let'"'"'s Encrypt schedule must stay'
grep -q "cron: '0 2 \* \* 3'" "$workflow" || fail_test 'the weekly full schedule must stay'
plan() { env -u SCHEDULE -u MODE -u DEPTH -u WRONG_KEY "$@" bash "$repo/scripts/ci/install-check-plan.sh" | tr '\n' ' '; }
[[ $(plan A=1) == 'depth=quick parts=["upgrade","fresh"] ' ]] || fail_test 'a run without inputs must be quick, on two servers'
[[ $(plan DEPTH=full) == 'depth=full parts=["all"] ' ]] || fail_test 'a full run must stay on one server (the restore needs the first install)'
[[ $(plan WRONG_KEY=true) == 'depth=quick parts=["all"] ' ]] || fail_test 'the wrong-key test must reach the restore'
[[ $(plan MODE=upgrade) == 'depth=quick parts=["upgrade"] ' ]] || fail_test 'a single mode must run alone'
[[ $(plan SCHEDULE='17 22 * * 0') == 'depth=quick parts=["fresh"] ' ]] || fail_test 'the Sunday run is a quick fresh install'
[[ $(plan SCHEDULE='0 2 * * 3') == 'depth=full parts=["all"] ' ]] || fail_test 'the Wednesday run is the full check'
grep -qF "CI_SUB: \${{ matrix.part == 'upgrade' && 'ci2' || 'ci' }}" "$workflow" || fail_test 'the two servers must use different names'
grep -qF 'run=$RUN_ID,part=$PART' "$workflow" || fail_test 'the cleanup must delete only the server of its own part'
! grep -q "&& '' ||" "$workflow" || fail_test "\"x && '' || y\" is always y: the Let's Encrypt run would get the CI certificate"
grep -qF "needs.openapi.outputs.depth == 'full'" "$workflow" || fail_test 'a failed full run must be reported'
grep -q "ISSUE_LABEL: nightly-check" "$workflow" || fail_test 'a failed nightly run must report under the nightly-check label'
grep -q 'depth=quick' "$repo/.github/workflows/server-release.yml" || fail_test 'server-release must dispatch the install check with depth=quick'

# 5. The failure report uses the nightly-check label and creates it when missing (bash-only mock gh).
mock="$work/gh"
cat > "$mock" <<'MOCK'
#!/usr/bin/env bash
echo "$*" >> "$MOCK_LOG"
case "$1 ${2:-}" in
  "issue list") echo '[]' ;;
  "issue create") echo "https://github.com/rzvdaniel/automaton/issues/321" ;;
esac
MOCK
chmod +x "$mock"
: > "$work/log"
MOCK_LOG="$work/log" GH_BIN="$mock" BOARD_SCRIPT=/bin/true AGENT_GH_TOKEN='' GITHUB_TOKEN='' GH_TOKEN='' \
  REPO=rzvdaniel/automaton VERSION=0.2.210 COMMIT_SHA=0123456789abcdef0123456789abcdef01234567 \
  RELEASE_RUN_URL=https://example.invalid/run/1 ISSUE_LABEL=nightly-check ISSUE_TITLE='Nightly install check failed' \
  bash "$repo/scripts/ci/report-install-check-failure.sh" > /dev/null
grep -q '^label create nightly-check' "$work/log" || fail_test 'the nightly-check label must be created when missing'
grep -q '^issue list .*--label nightly-check' "$work/log" || fail_test 'existing issues must be looked up by the nightly-check label'
grep -q '^issue create .*--label nightly-check' "$work/log" || fail_test 'the issue must carry the nightly-check label'

# 6. No path fetches a CLI from an older release (#2097): base installs use the candidate CLI (install_cli_binary)
# when the run provides one, otherwise the release under check. The server installer may still come from the
# previous release (the upgrade test installs it); only the CLI source is pinned.
checks_body=$(sed -n '/^checks() {/,/^}/p' "$script")
[[ "$checks_body" != *cli_ver* ]] || fail_test 'checks() must not take a CLI version (an older release has no CLI files)'
grep -qF 'releases/download/server-v$VERSION/install.sh' <<< "$checks_body" || fail_test 'checks() must download the CLI of the release under check'
! grep -Eq '(^|[[:space:]])checks "[^"]*" +[^[:space:]]+ +[^[:space:]]' "$script" || fail_test 'no checks call may pass a third (CLI version) argument'
grep -q 'install_cli_binary' "$script" || fail_test 'base installs must still use the candidate CLI when the run provides one'

grep -q '^VALID_STEPS=(.* secrets twofactor api)' "$script" || fail_test 'twofactor must be a valid step, the rest of the list unchanged'
[[ "$(sed -n '/^check_two_factor() {/,/^}/p' "$script")" == *'step_selected twofactor && depth_is_full || return 0'* ]] || fail_test 'the two-factor step must return early unless depth is full'
grep -q '^        check_two_factor$' "$script" || fail_test 'the full run must call check_two_factor'
two_factor="$repo/scripts/ci/two-factor-check.sh"
bash -n "$two_factor" || fail_test 'two-factor-check.sh must parse'
! grep -nE 'echo[^|]*\$(ADMIN_PASSWORD|secret|token|recovery)|printf[^|]*\$ADMIN_PASSWORD' "$two_factor" || fail_test 'two-factor-check.sh must not print the password, secret or tokens'
code=$(source <(sed -n '/^totp() {/,/^}/p' "$two_factor"); totp GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ)
[[ "$code" =~ ^[0-9]{6}$ ]] || fail_test 'totp must print six digits'

# 4. A full run names its depth in the run title and refreshes the release summary when it ends (#2310).
grep -q "^run-name: .*inputs.depth || .*'quick'" "$workflow" || fail_test 'the run title must carry the depth'
grep -q 'release-summary.py --version "\$VERSION" --update-existing' "$workflow" || fail_test 'a full run must refresh the release summary'
[[ $(sed -n '/^  update-release-summary:/,$p' "$workflow") == *"outputs.depth == 'full'"* ]] || fail_test 'only a full run refreshes the summary'

echo 'install-check-depth-test: ok'
