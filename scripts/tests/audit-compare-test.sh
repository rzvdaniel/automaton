#!/usr/bin/env bash
# Tests for scripts/audit-compare.sh: only advisories the tree adds versus the base fail (#2070).
# Hermetic: a stub npm serves fixture audits keyed by the project name, no registry calls.
#   bash scripts/tests/audit-compare-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
fail_test() { echo "FAIL: $*" >&2; exit 1; }
command -v node >/dev/null || fail_test "node is required"
command -v git >/dev/null || fail_test "git is required"

mkdir -p "$work/bin" "$work/fixtures"
# The stub answers `npm audit` from the fixture named after the project's package.json,
# so the tree audit and the base audit each get their own canned report.
cat >"$work/bin/npm" <<'SH'
#!/usr/bin/env bash
name=$(node -p "require('./package.json').name")
cat "$AUDIT_FIXTURES/$name.json"
SH
chmod +x "$work/bin/npm"
export PATH="$work/bin:$PATH" AUDIT_FIXTURES=$work/fixtures

ws='"ws":{"name":"ws","severity":"high","via":[{"url":"https://github.com/advisories/GHSA-37g9-w4hg-h9qr","severity":"high","title":"ws: Memory exhaustion DoS"}]}'
new_crit='"left-pad":{"name":"left-pad","severity":"critical","via":[{"url":"https://github.com/advisories/GHSA-new-advisory","severity":"critical","title":"left-pad: example"}]}'
moderate='"terser":{"name":"terser","severity":"moderate","via":[{"url":"https://github.com/advisories/GHSA-moderate","severity":"moderate","title":"terser: example"}]}'
no_url='"mystery":{"name":"mystery","severity":"high","via":["mystery","transitive-dep"]}'
audit() { printf '{"auditReportVersion":2,"vulnerabilities":{%s}}' "$1"; }
audit "$ws" >"$work/fixtures/base-proj.json"
audit "$ws" >"$work/fixtures/pr-same.json"
audit "$ws,$new_crit" >"$work/fixtures/pr-added.json"
audit "" >"$work/fixtures/pr-clean.json"
audit "$moderate" >"$work/fixtures/pr-moderate.json"
audit "$no_url" >"$work/fixtures/pr-nourl.json"
echo '{"error":{"code":"ENET","summary":"network down"}}' >"$work/fixtures/pr-broken.json"

# A repo whose `base` branch holds the base manifests; the working tree is the pull request.
git -C "$work" init -q -b base repo
echo '{"name":"base-proj","version":"1.0.0"}' >"$work/repo/proj-package.json"
mkdir -p "$work/repo/proj"
mv "$work/repo/proj-package.json" "$work/repo/proj/package.json"
echo '{"name":"base-proj","lockfileVersion":3,"packages":{}}' >"$work/repo/proj/package-lock.json"
git -C "$work/repo" -c user.email=t@t -c user.name=t add proj
git -C "$work/repo" -c user.email=t@t -c user.name=t commit -qm base
git -C "$work/repo" checkout -qb pr
# A base ref without the project directory at all.
git -C "$work/repo" checkout -q -b empty-base base
git -C "$work/repo" -c user.email=t@t -c user.name=t rm -q -r proj
git -C "$work/repo" -c user.email=t@t -c user.name=t commit -qm empty
git -C "$work/repo" checkout -q pr

cd "$work/repo"
run_case() { # <fixture-name> [extra args...]: run the script against the `base` ref, print "rc=<n> <output>".
  echo "{\"name\":\"$1\",\"version\":\"1.0.0\"}" >proj/package.json
  shift
  rc=0; out=$(bash "$repo/scripts/audit-compare.sh" proj --base-ref=base "$@" 2>&1) || rc=$?
  printf 'rc=%s %s' "$rc" "$out"
}

# Same advisory on both sides passes.
r=$(run_case pr-same); [[ $r == rc=0*"adds no high+ advisory"* ]] || fail_test "same: $r"
# An added critical advisory fails and is named.
r=$(run_case pr-added); [[ $r == rc=1*"adds 1 advisory"* && $r == *"left-pad (critical) https://github.com/advisories/GHSA-new-advisory"* ]] || fail_test "added: $r"
# A removed advisory passes.
r=$(run_case pr-clean); [[ $r == rc=0*"adds no high+ advisory"* ]] || fail_test "removed: $r"
# Below the level passes at high, fails at moderate; high passes at critical.
r=$(run_case pr-moderate); [[ $r == rc=0* ]] || fail_test "moderate-at-high: $r"
r=$(run_case pr-moderate --audit-level=moderate); [[ $r == rc=1*"terser (moderate)"* ]] || fail_test "moderate-at-moderate: $r"
r=$(run_case pr-same --audit-level=critical); [[ $r == rc=0* ]] || fail_test "high-at-critical: $r"
# An entry with no advisory URL still fails when it is new.
r=$(run_case pr-nourl); [[ $r == rc=1*"mystery (high)"* ]] || fail_test "no-url: $r"
# A broken tree audit fails closed.
r=$(run_case pr-broken); [[ $r == rc=1*"the tree audit failed: network down"* ]] || fail_test "broken: $r"
# No baseline on the base ref: a clean tree passes, an advisory fails.
echo '{"name":"pr-clean","version":"1.0.0"}' >proj/package.json
rc=0; out=$(bash "$repo/scripts/audit-compare.sh" proj --base-ref=empty-base 2>&1) || rc=$?
[[ $rc == 0 && $out == *"not on empty-base"* && $out == *"(0 in the tree, no baseline)"* ]] || fail_test "empty-base-clean: rc=$rc $out"
echo '{"name":"pr-added","version":"1.0.0"}' >proj/package.json
rc=0; out=$(bash "$repo/scripts/audit-compare.sh" proj --base-ref=empty-base 2>&1) || rc=$?
[[ $rc == 1 && $out == *"adds 2 advisories"* ]] || fail_test "empty-base-added: rc=$rc $out"
# Usage errors.
rc=0; bash "$repo/scripts/audit-compare.sh" >/dev/null 2>&1 || rc=$?; [[ $rc == 2 ]] || fail_test "no-args rc=$rc"
rc=0; bash "$repo/scripts/audit-compare.sh" proj --audit-level=bogus >/dev/null 2>&1 || rc=$?; [[ $rc == 2 ]] || fail_test "bad-level rc=$rc"

echo "audit-compare-test: all cases passed"
