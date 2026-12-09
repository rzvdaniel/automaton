#!/usr/bin/env bash
# ZAP exit codes 0, 2 and an error (#2306), and the 10-day warning with an old, a recent and no successful run.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
. "$here/ci/zap-exit.sh"
[[ $(zap_exit_class 0) == clean && $(zap_exit_class 2) == warnings && $(zap_exit_class 1) == error && $(zap_exit_class 137) == error ]] \
    || { echo 'wrong ZAP exit class'; exit 1; }

work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
cat > "$work/gh" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$STUB_LOG"
if [[ "$1 $2" == "run list" ]]; then echo "$LAST"; exit 0; fi
if [[ "$1 $2" == "issue list" ]]; then [[ -f "$STUB_LOG.created" ]] && echo 7 || true; exit 0; fi
[[ "$1 $2" == "issue create" ]] && touch "$STUB_LOG.created"
exit 0
GH
chmod +x "$work/gh"
export GH_BIN="$work/gh" STUB_LOG="$work/log" REPO=o/r NOW=1800000000
count() { grep -c "^$1" "$STUB_LOG" || true; }
: > "$STUB_LOG"
LAST=$(date -u -d @$((NOW - 3 * 86400)) +%FT%TZ) bash "$here/ci/full-scan-freshness.sh" >/dev/null
[[ $(count 'issue') == 0 ]] || { echo 'recent success must not file'; exit 1; }
LAST=$(date -u -d @$((NOW - 11 * 86400)) +%FT%TZ) bash "$here/ci/full-scan-freshness.sh" >/dev/null
[[ $(count 'issue create') == 1 ]] || { echo 'old success must file one issue'; exit 1; }
LAST='' bash "$here/ci/full-scan-freshness.sh" >/dev/null
[[ $(count 'issue create') == 1 && $(count 'issue comment 7') == 1 ]] || { echo 'no success must comment, not file again'; exit 1; }
# ZAP's files in the work directory cannot be removed by the runner: the cleanup falls back to the image, and its status stays 0 (#2306).
. "$here/ci/scan-cleanup.sh"
mkdir "$work/bin" "$work/stuck"
printf '#!/usr/bin/env bash\nexit 1\n' > "$work/bin/rm"; printf '#!/usr/bin/env bash\necho "$*" >> "$STUB_LOG.docker"\nexit 1\n' > "$work/bin/docker"
chmod +x "$work/bin/rm" "$work/bin/docker"
: > "$STUB_LOG.docker"
PATH="$work/bin:$PATH" scan_cleanup "$work/stuck" img || { echo 'cleanup must never fail'; exit 1; }
grep -q -- '--user 0' "$STUB_LOG.docker" || { echo 'cleanup must fall back to the image'; exit 1; }
# The ZAP image is pinned (#2346).
grep -qE '^zap_version=[0-9]+\.[0-9]+\.[0-9]+$' "$here/ci/release-full-scan.sh" && ! grep -q 'zaproxy:stable' "$here/ci/release-full-scan.sh" || { echo 'ZAP image must have a version tag'; exit 1; }
# No workflow uploads the report as an artifact (only openapi.json).
[[ $(grep -c 'upload-artifact' "$here/../.github/workflows/security-full-scan.yml") == 1 ]] || { echo 'scan workflow must not upload the report'; exit 1; }
# Proof block: counts and job status, a missing job fails and is named, no alert details.
cat > "$work/ok.log" <<'LOG'
Job spiderAjax started
Job spiderAjax finished
Job openapi started
Job openapi finished
Job activeScan started
Job activeScan finished, 120 requests
Job activeScan started
Job activeScan finished, 80 requests
LOG
echo '{"site":[{"alerts":[{"riskcode":"3","name":"SECRETNAME"},{"riskcode":"1"},{"riskcode":"0"}]}]}' > "$work/full.json"
python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/full.json" --zap-version 2.17.1 > "$work/proof.md"
grep -q 'High 1, Medium 0, Low 1' "$work/proof.md" && grep -q 'ZAP 2.17.1' "$work/proof.md" && grep -q 'equests sent by the active scans: 200' "$work/proof.md" || { echo 'proof block wrong'; exit 1; }
! grep -q SECRETNAME "$work/proof.md" || { echo 'proof block must not hold alert details'; exit 1; }
grep -v 'activeScan' "$work/ok.log" > "$work/bad.log"
if python3 -I "$here/ci/full-scan-proof.py" --log "$work/bad.log" --report "$work/full.json" --zap-version 2.17.1 > "$work/bad.md" 2> "$work/bad.err"; then echo 'missing active scans must fail'; exit 1; fi
grep -q "Active scans" "$work/bad.err" || { echo 'failed job must be named'; exit 1; }
echo 'Job openapi error: bad spec' >> "$work/ok.log"
if python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/full.json" --zap-version 2.17.1 >/dev/null 2>&1; then echo 'job error must fail'; exit 1; fi
# ZAP stopped early on an authentication failure (shape of the real run's full.json): the scan fails and says why.
cat > "$work/ok.log" <<'LOG'
Job spiderAjax started
Job spiderAjax finished
Job openapi started
Job openapi finished
Job activeScan started
Job activeScan finished, 120 requests
Job activeScan started
Job activeScan finished, 80 requests
LOG
echo '{"site":[],"stoppingInsight":{"level":"HIGH","insight":"insight.auth.failure","site":"https://api.ci.automatontest.fyi","statistic":100}}' > "$work/stop.json"
if python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/stop.json" --zap-version 2.17.1 > "$work/stop.md" 2> "$work/stop.err"; then echo 'a stopped scan must fail'; exit 1; fi
grep -q 'stopped early: yes (HIGH insight.auth.failure' "$work/stop.md" && grep -q '100 percent' "$work/stop.md" && grep -q 'stopped the scan early' "$work/stop.err" || { echo 'stopping insight not shown'; exit 1; }
echo '{"site":[],"insights":[{"insight":"insight.auth.failure","site":"https://api.x","percentage":95}]}' > "$work/rate.json"
if python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/rate.json" --zap-version 2.17.1 >/dev/null 2>&1; then echo 'a high failure share must fail'; exit 1; fi
echo '{"site":[],"insights":[{"insight":"insight.auth.failure","site":"https://api.x","percentage":33}]}' > "$work/rate.json"
python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/rate.json" --zap-version 2.17.1 >/dev/null 2>&1 || { echo 'a low failure share must pass'; exit 1; }
# Key probe: an accepted key (this run: 18 of 40 answered 200) passes a 100 percent share; a rejected key fails it.
echo '{"site":[],"insights":[{"insight":"insight.auth.failure","site":"https://api.x","percentage":100}]}' > "$work/rate.json"
printf '200 18\n400 3\n401 17\n403 1\n405 1\n' > "$work/probe.txt"
python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/rate.json" --probe "$work/probe.txt" --zap-version 2.17.1 > "$work/p.md" 2>/dev/null || { echo 'accepted key must pass'; exit 1; }
grep -q 'ZAP measure, key accepted' "$work/p.md" && grep -q '18 of 40 probed endpoints answered the key, 17 need a session' "$work/p.md" || { echo 'coverage line missing'; exit 1; }
printf '401 40\n' > "$work/probe.txt"
if python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/rate.json" --probe "$work/probe.txt" --zap-version 2.17.1 >/dev/null 2>&1; then echo 'all 401 must fail'; exit 1; fi
# Publishing: files go to the private repository (also on a failure: no full.html), the public output holds the issue link only.
cat > "$work/ghpub" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$STUB_LOG.pub"
[[ "$1 $2" == "api -X" ]] && { echo "https://example/private/$4"; exit 0; }
[[ "$1" == api ]] && exit 1
[[ "$1 $2" == "issue create" ]] && { echo https://example/private/issues/1; exit 0; }
GH
chmod +x "$work/ghpub"; : > "$STUB_LOG.pub"
mkdir "$work/rep"; echo '{}' > "$work/rep/full.json"; echo log > "$work/rep/zap.log"
out=$(GH_BIN="$work/ghpub" REPORTS_REPO=o/private AGENT_GH_TOKEN=tok NOW_DATE=2026-12-09 bash "$here/ci/publish-full-scan-report.sh" "$work/rep" 0.2.1 "$work/proof.md")
[[ "$out" == *issues/1 ]] || { echo 'publish must print the issue link'; exit 1; }
grep -q 'contents/scans/2026-12-09-0.2.1/full.json' "$STUB_LOG.pub" && grep -q 'zap.log' "$STUB_LOG.pub" && grep -q -- '--title Scan 2026-12-09' "$STUB_LOG.pub" || { echo 'report files and issue missing'; exit 1; }
[[ "$(echo "$out")" != *tok* ]] || { echo 'token leaked'; exit 1; }
echo 'full-scan-test: ok' 
# Findings are filed in the private reports repository, known there (open or closed) is not filed again, no board card (#2368).
cat > "$work/ghfile" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$STUB_LOG.file"
if [[ "$1 $2" == "issue list" ]]; then [[ "$*" == *"-R o/automaton-reports"* ]] && echo "Full scan finding: Known on https://x/a"; exit 0; fi
exit 0
GH
chmod +x "$work/ghfile"; : > "$STUB_LOG.file"
echo '[{"level":"High","title":"Known","id":"1","where":"https://x/a"},{"level":"High","title":"New","id":"2","where":"https://x/b"}]' > "$work/failing.json"
GH_BIN="$work/ghfile" FAILING_JSON="$work/failing.json" REPORTS_REPO=o/automaton-reports AGENT_GH_TOKEN=t RUN_URL=u VERSION=1 OWNER=o bash "$here/ci/file-full-scan-findings.sh" >/dev/null
[[ $(grep -c '^issue create' "$STUB_LOG.file") == 1 ]] && grep -q '^issue create -R o/automaton-reports --title Full scan finding: New' "$STUB_LOG.file" || { echo 'only the new finding is filed, in the reports repository'; exit 1; }
! grep -qi 'board 17\|Inbox' "$STUB_LOG.file" || { echo 'body must not hold a card instruction'; exit 1; }
! grep '^issue' "$STUB_LOG.file" | grep -qv -- '-R o/automaton-reports' || { echo 'every issue command names the reports repository'; exit 1; }
grep -q 'file-full-scan-findings.sh' "$here/../.github/workflows/security-full-scan.yml" && grep -q 'REPORTS_REPO: .*automaton-reports' "$here/../.github/workflows/security-full-scan.yml" || { echo 'workflow must file into the reports repository'; exit 1; }
