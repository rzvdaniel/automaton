#!/usr/bin/env bash
# Fail only when the working tree adds an npm advisory the base ref lacks (#2070).
# A pull request that touches no dependency passes even while the base branch has
# a known advisory; a pull request that adds one still fails. Pushes to main keep
# the full `npm audit` gate in tests.yml, and the nightly dependency-audit.yml run
# files the advisory issue.
#
# Usage: scripts/audit-compare.sh <dir> [--audit-level=high] [--base-ref=origin/main]
#   <dir> is repo-relative and must hold package.json and package-lock.json.
set -euo pipefail

dir=${1:-}
level=high
base_ref=origin/main
if [[ $# -gt 0 ]]; then shift; fi
for arg in "$@"; do
  case $arg in
    --audit-level=*) level=${arg#*=} ;;
    --base-ref=*) base_ref=${arg#*=} ;;
    *) echo "audit-compare: unknown argument '$arg'" >&2; exit 2 ;;
  esac
done
case $level in
  info|low|moderate|high|critical) ;;
  *) echo "audit-compare: unknown --audit-level='$level'" >&2; exit 2 ;;
esac
[[ -n $dir ]] || { echo "usage: scripts/audit-compare.sh <dir> [--audit-level=high] [--base-ref=origin/main]" >&2; exit 2; }
command -v node >/dev/null || { echo "audit-compare: node is required" >&2; exit 1; }
command -v npm >/dev/null || { echo "audit-compare: npm is required" >&2; exit 1; }
root=$(git rev-parse --show-toplevel)
[[ -f $root/$dir/package.json && -f $root/$dir/package-lock.json ]] \
  || { echo "audit-compare: $dir has no package.json and package-lock.json" >&2; exit 2; }

work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT

run_audit() { # <project-dir> <out.json>: npm audit as JSON; the exit code is ignored, the JSON is the result.
  (cd "$1" && npm audit --json --omit=dev >"$2" 2>"$2.err") || true
  [[ -s $2 ]] || { echo "audit-compare: npm audit in $1 produced no output:" >&2; cat "$2.err" >&2; exit 1; }
}

run_audit "$root/$dir" "$work/pr.json"

# Baseline: the base ref's manifests audited in an empty directory (npm audit reads
# the lockfile, so no install is needed). When the base lacks the files there is no
# baseline and any advisory in the tree fails, the same as a full audit.
baseline_empty=0
if git -C "$root" show "$base_ref:$dir/package.json" >"$work/package.json" 2>/dev/null \
  && git -C "$root" show "$base_ref:$dir/package-lock.json" >"$work/package-lock.json" 2>/dev/null; then
  mkdir -p "$work/base" && mv "$work/package.json" "$work/package-lock.json" "$work/base/"
  run_audit "$work/base" "$work/base.json"
else
  echo "audit-compare: warning: $dir is not on $base_ref; auditing the tree without a baseline" >&2
  echo '{"vulnerabilities":{}}' >"$work/base.json"
  baseline_empty=1
fi

NODE_LEVEL=$level NODE_PR=$work/pr.json NODE_BASE=$work/base.json \
  NODE_DIR=$dir NODE_REF=$base_ref NODE_NO_BASELINE=$baseline_empty \
  node - <<'JS'
const fs = require("node:fs");
const order = { info: 0, low: 1, moderate: 2, high: 3, critical: 4 };
const min = order[process.env.NODE_LEVEL];

function load(path, what) {
  let report;
  try {
    report = JSON.parse(fs.readFileSync(path, "utf8"));
  } catch (err) {
    console.error(`audit-compare: ${what} is not JSON: ${err.message}`);
    const log = fs.readFileSync(`${path}.err`, "utf8").trim();
    if (log) console.error(log.split("\n").slice(-5).join("\n"));
    process.exit(1);
  }
  if (report.error) {
    console.error(`audit-compare: ${what} failed: ${report.error.summary || report.error.code}`);
    process.exit(1);
  }
  return report;
}

// An advisory is its GHSA URL; entries without one fall back to name and severity
// so an unidentified new vulnerability still fails rather than passing silently.
function advisories(report) {
  const found = new Map();
  for (const [name, vuln] of Object.entries(report.vulnerabilities || {})) {
    if ((order[vuln.severity] ?? 0) < min) continue;
    const urls = [...new Set((vuln.via || [])
      .filter((item) => item && typeof item === "object" && item.url)
      .map((item) => item.url))];
    if (urls.length === 0) urls.push(`no-advisory-url:${name}:${vuln.severity}`);
    for (const url of urls) found.set(url, `${name} (${vuln.severity}) ${url}`);
  }
  return found;
}

const pr = advisories(load(process.env.NODE_PR, "the tree audit"));
const base = advisories(load(process.env.NODE_BASE, `the ${process.env.NODE_REF} audit`));
const added = [...pr.keys()].filter((url) => !base.has(url));
if (added.length > 0) {
  const noun = added.length === 1 ? "advisory" : "advisories";
  console.log(`audit-compare: ${process.env.NODE_DIR} adds ${added.length} ${noun} `
    + `(severity ${process.env.NODE_LEVEL} or higher) not on ${process.env.NODE_REF}:`);
  for (const url of added) console.log(`- ${pr.get(url)}`);
  process.exit(1);
}
const baseline = process.env.NODE_NO_BASELINE === "1" ? "no baseline" : `${base.size} on ${process.env.NODE_REF}`;
console.log(`audit-compare: ${process.env.NODE_DIR} adds no ${process.env.NODE_LEVEL}+ advisory `
  + `(${pr.size} in the tree, ${baseline})`);
JS
