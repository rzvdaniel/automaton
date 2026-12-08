#!/usr/bin/env bash
# Tests for the install check slow-run warning (#2295).
#   bash scripts/tests/install-check-timing-test.sh
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
compare="$repo/scripts/ci/compare-install-check-timing.sh"
workflow="$repo/.github/workflows/release-install-check.yml"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail_test() { echo "FAIL: $*" >&2; exit 1; }

timing() { # timing FILE TOTAL INSTALL_SECONDS
    printf '{"depth":"quick","mode":"all","total":%s,"steps":[{"name":"Install","seconds":%s},{"name":"Smoke","seconds":100}]}\n' "$2" "$3" > "$1"
}
history() { mkdir -p "$work/$1"; for i in $(seq 1 "$2"); do timing "$work/$1/$i.json" 840 300; done; }

cat > "$work/gh" <<'S'
#!/usr/bin/env bash
echo "$*" >> "$GH_LOG"
S
chmod +x "$work/gh"
export GH_BIN="$work/gh" GH_LOG="$work/gh.log" REPORT=1 REPO=o/r
: > "$GH_LOG"

history h10 10
timing "$work/slow.json" 1260 700
out=$("$compare" "$work/slow.json" "$work/h10")
[[ "$out" == *'::warning::'*'Install (+400s)'* ]] || fail_test "slower than 30% must warn and name the steps: $out"
grep -q 'issue create' "$GH_LOG" || fail_test 'a warning must file an issue'

timing "$work/ok.json" 1000 400
: > "$GH_LOG"
out=$("$compare" "$work/ok.json" "$work/h10")
[[ "$out" != *'::warning::'* && ! -s "$GH_LOG" ]] || fail_test "within range must be silent: $out"

history h4 4
out=$("$compare" "$work/slow.json" "$work/h4")
[[ "$out" != *'::warning::'* && "$out" == *'Only 4 earlier results'* && ! -s "$GH_LOG" ]] || fail_test "fewer than 5 results must say so and be silent: $out"

"$compare" "$work/missing.json" "$work/missing-dir" > /dev/null || fail_test 'a missing artifact must not fail'
"$compare" "$work/slow.json" "$work/missing-dir" > /dev/null || fail_test 'missing history must not fail'

echo '{broken' > "$work/h10/bad.json"
"$compare" "$work/slow.json" "$work/h10" > /dev/null || fail_test 'a broken file must not fail'

grep -qF 'name: install-check-timing-' "$workflow" && grep -qF 'TIMING_FILE' "$workflow" || fail_test 'the workflow must upload the timing file named by depth and mode'
grep -q 'retention-days: 90' "$workflow" || fail_test 'the timing artifact must be kept 90 days'
step=$(sed -n '/- name: Compare install check timing/,/^      - name: Upload Studio/p' "$workflow")
[[ "$step" == *'continue-on-error: true'* && "$step" == *'compare-install-check-timing.sh'* ]] || fail_test 'the compare step must be continue-on-error'
[[ "$step" == *'default_branch'* ]] || fail_test 'only runs on the default branch are compared'

echo 'install-check-timing-test: ok'
