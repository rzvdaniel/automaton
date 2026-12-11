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
Job activeScan started
Job activeScan finished, 0 requests
LOG
echo '{"site":[{"alerts":[{"riskcode":"3","name":"SECRETNAME"},{"riskcode":"1"},{"riskcode":"0"}]}]}' > "$work/full.json"
python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/full.json" --zap-version 2.17.1 > "$work/proof.md"
grep -q 'High 1, Medium 0, Low 1' "$work/proof.md" && grep -q 'ZAP 2.17.1' "$work/proof.md" && grep -q 'equests sent by the active scans: 200' "$work/proof.md" || { echo 'proof block wrong'; exit 1; }
! grep -q SECRETNAME "$work/proof.md" || { echo 'proof block must not hold alert details'; exit 1; }
grep -v 'activeScan' "$work/ok.log" > "$work/bad.log"
head -n 4 "$work/ok.log" > "$work/two.log"; printf 'Job activeScan started\nJob activeScan finished, 120 requests\nJob activeScan started\nJob activeScan finished, 80 requests\n' >> "$work/two.log"
if python3 -I "$here/ci/full-scan-proof.py" --log "$work/two.log" --report "$work/full.json" --zap-version 2.17.1 >/dev/null 2>&1; then echo 'two active scans must fail'; exit 1; fi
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
Job activeScan started
Job activeScan finished, 0 requests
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
# Publishing: files go to the private repository (Markdown full.md, never full.html), the public output holds the issue link only.
cat > "$work/ghpub" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$STUB_LOG.pub"
[[ "$1 $2" == "api -X" ]] && { echo "https://example/private/$4"; exit 0; }
[[ "$1" == api ]] && exit 1
[[ "$1 $2" == "issue create" ]] && { echo https://example/private/issues/1; exit 0; }
GH
chmod +x "$work/ghpub"; : > "$STUB_LOG.pub"
mkdir "$work/rep"; echo '{}' > "$work/rep/full.json"; echo log > "$work/rep/zap.log"; printf '# Report\n' > "$work/rep/full.md"; echo "<html>" > "$work/rep/full.html"
out=$(GH_BIN="$work/ghpub" REPORTS_REPO=o/private AGENT_GH_TOKEN=tok NOW_DATE=2026-12-09 bash "$here/ci/publish-full-scan-report.sh" "$work/rep" 0.2.1 "$work/proof.md")
[[ "$out" == *issues/1 ]] || { echo 'publish must print the issue link'; exit 1; }
grep -q 'contents/scans/2026-12-09-0.2.1/full.json' "$STUB_LOG.pub" && grep -q 'zap.log' "$STUB_LOG.pub" && grep -q -- '--title Scan 2026-12-09' "$STUB_LOG.pub" || { echo 'report files and issue missing'; exit 1; }
[[ "$(echo "$out")" != *tok* ]] || { echo 'token leaked'; exit 1; }
grep -q 'scans/2026-12-09-0.2.1/full.md' "$STUB_LOG.pub" && ! grep -q 'full.html' "$STUB_LOG.pub" || { echo 'full.md must be published and full.html not'; exit 1; }
grep -q 'template: traditional-md' "$here/ci/zap-full-plan.yaml" && grep -q 'reportFile: full.md' "$here/ci/zap-full-plan.yaml" || { echo 'plan must write full.md'; exit 1; }
true
# Findings are filed in the private reports repository, known there (open or closed) is not filed again, no board card (#2368).
cat > "$work/ghfile" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$STUB_LOG.file"
if [[ "$1 $2" == "issue list" ]]; then [[ "$*" == *"-R o/automaton-reports"* ]] && printf "5\tFull scan finding: Known on https://x/a\n"; exit 0; fi
exit 0
GH
chmod +x "$work/ghfile"; : > "$STUB_LOG.file"
echo '[{"level":"High","title":"Known","id":"1","where":"https://x/a"},{"level":"High","title":"New","id":"2","where":"https://x/b"}]' > "$work/failing.json"
GH_BIN="$work/ghfile" FAILING_JSON="$work/failing.json" REPORTS_REPO=o/automaton-reports AGENT_GH_TOKEN=t RUN_URL=u VERSION=1 OWNER=o bash "$here/ci/file-full-scan-findings.sh" >/dev/null
[[ $(grep -c '^issue create' "$STUB_LOG.file") == 1 ]] && grep -q '^issue create -R o/automaton-reports --title Full scan finding: New' "$STUB_LOG.file" || { echo 'only the new finding is filed, in the reports repository'; exit 1; }
[[ $(grep -c "^issue comment 5 -R o/automaton-reports" "$STUB_LOG.file") == 1 ]] || { echo "known finding must get the run as a comment"; exit 1; }
! grep -qi 'board 17\|Inbox' "$STUB_LOG.file" || { echo 'body must not hold a card instruction'; exit 1; }
! grep '^issue' "$STUB_LOG.file" | grep -qv -- '-R o/automaton-reports' || { echo 'every issue command names the reports repository'; exit 1; }
grep -q 'file-full-scan-findings.sh' "$here/../.github/workflows/security-full-scan.yml" && grep -q 'REPORTS_REPO: .*automaton-reports' "$here/../.github/workflows/security-full-scan.yml" || { echo 'workflow must file into the reports repository'; exit 1; }
# summary.json (#2360): result, reason and counts for pass, authentication share, stopped plan and a missing job; no alert detail.
sum() { python3 -I "$here/ci/full-scan-proof.py" --summary "$work/s.json" --server-version 0.2.1 --zap-version 2.17.1 "$@" >/dev/null 2>&1 || true; }
echo '{"site":[{"alerts":[{"riskcode":"2","name":"SECRETNAME","uri":"https://secret.example/x","evidence":"EVID"}]}]}' > "$work/m.json"
sum --log "$work/ok.log" --report "$work/m.json"
jq -e '.result == "pass" and .alerts.medium == 1 and .jobs.active_scans == "ok" and .server_version == "0.2.1" and .schema_version == 1' "$work/s.json" >/dev/null || { echo 'pass summary wrong'; exit 1; }
! grep -q 'SECRETNAME\|secret.example\|EVID' "$work/s.json" || { echo 'summary must not hold alert details'; exit 1; }
echo '{"site":[],"insights":[{"insight":"insight.auth.failure","site":"https://api.x","percentage":95}]}' > "$work/rate.json"
sum --log "$work/ok.log" --report "$work/rate.json"
jq -e '.result == "fail" and (.reason | test("authentication failure share")) and .auth_failure_share["https://api.x"] == 95' "$work/s.json" >/dev/null || { echo 'auth share summary wrong'; exit 1; }
sum --log "$work/ok.log" --report "$work/stop.json"
jq -e '.result == "fail" and .stopped_early == true' "$work/s.json" >/dev/null || { echo 'stopped summary wrong'; exit 1; }
printf '200 18\n401 17\n403 1\n400 4\n' > "$work/probe.txt"
sum --log "$work/bad.log" --report "$work/m.json" --probe "$work/probe.txt"
jq -e '.result == "fail" and .jobs.active_scans == "not run" and (.reason | test("Active scans")) and .key_probe == {answered: 18, probed: 40, refused: 18}' "$work/s.json" >/dev/null || { echo 'missing job summary wrong'; exit 1; }
# Publishing stores summary.json in the folder and as scans/latest.json, equal to the newest summary.
cat > "$work/ghsum" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$STUB_LOG.sum"
if [[ "$1 $2" == "api -X" ]]; then cp "$6" "$STUB_LOG.body.$(basename "$4")"; echo "https://example/private/$4"; exit 0; fi
[[ "$1" == api ]] && exit 1
echo https://example/private/issues/2
GH
chmod +x "$work/ghsum"; : > "$STUB_LOG.sum"
cp "$work/s.json" "$work/rep/summary.json"
GH_BIN="$work/ghsum" REPORTS_REPO=o/private AGENT_GH_TOKEN=tok NOW_DATE=2026-12-09 bash "$here/ci/publish-full-scan-report.sh" "$work/rep" 0.2.1 "$work/proof.md" >/dev/null
grep -q 'contents/scans/2026-12-09-0.2.1/summary.json' "$STUB_LOG.sum" && grep -q 'contents/scans/latest.json' "$STUB_LOG.sum" || { echo 'summary and latest.json not stored'; exit 1; }
[[ "$(jq -S . < <(jq -r .content "$STUB_LOG.body.latest.json" | base64 -d))" == "$(jq -S . < <(jq -r .content "$STUB_LOG.body.summary.json" | base64 -d))" ]] || { echo 'latest.json must equal the summary'; exit 1; }
jq -r .content "$STUB_LOG.body.summary.json" | base64 -d | jq -e '.report_folder == "scans/2026-12-09-0.2.1"' >/dev/null || { echo 'report_folder missing'; exit 1; }
# A run that could not scan writes a did_not_run record with the stage.
: > "$STUB_LOG.sum"; : > "$STUB_LOG"; rm -f "$STUB_LOG.created"
GH_BIN="$work/ghsum" REPORTS_REPO=o/private AGENT_GH_TOKEN=tok NOW_DATE=2026-12-09 REPO=o/r RUN_URL=u VERSION=0.2.1 STAGE=not-started bash "$here/ci/report-full-scan-failure.sh" >/dev/null
jq -r .content "$STUB_LOG.body.latest.json" | base64 -d | jq -e '.result == "did_not_run" and .stage == "not-started"' >/dev/null || { echo 'did_not_run record missing'; exit 1; }
# Canary (#2348): the planted weakness must be in the report; it is not counted and never filed.
. "$here/ci/scan-canary.sh"
chost=$(canary_host x.test)
cjson() { echo "{\"site\":[{\"@name\":\"http://$chost:$canary_port\",\"alerts\":[$1]},{\"@name\":\"https://api.x.test\",\"alerts\":[{\"riskcode\":\"1\",\"pluginid\":\"1\"}]}]}"; }
cjson "{\"riskcode\":\"3\",\"pluginid\":\"$canary_rule_id\",\"alert\":\"CanaryXss\"}" > "$work/canary-yes.json"
cjson '{"riskcode":"1","pluginid":"10037"}' > "$work/canary-no.json"
python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/canary-yes.json" --zap-version 2.17.1 --canary-host "$chost" --canary-rule "$canary_rule_id" > "$work/c.md" 2>/dev/null || { echo 'report with the canary finding must pass'; exit 1; }
grep -q 'High 0, Medium 0, Low 1' "$work/c.md" && grep -q 'Canary finding (rule 40012): found' "$work/c.md" || { echo 'canary must be shown and not counted'; exit 1; }
if python3 -I "$here/ci/full-scan-proof.py" --log "$work/ok.log" --report "$work/canary-no.json" --zap-version 2.17.1 --canary-host "$chost" --canary-rule "$canary_rule_id" > "$work/c.md" 2> "$work/c.err"; then echo 'report without the canary finding must fail'; exit 1; fi
grep -q 'canary finding' "$work/c.err" && grep -q "$chost" "$work/c.err" || { echo 'missing canary must be named'; exit 1; }
printf '# a\n' > "$work/allow.txt"
python3 -I "$here/ci/scan-report.py" --allowlist "$work/allow.txt" --zap "api-full=$work/canary-yes.json" --skip-site "$chost" --failing-json "$work/cf.json" >/dev/null || { echo 'canary finding must not fail the report'; exit 1; }
[[ ! -s "$work/cf.json" || $(jq length "$work/cf.json") == 0 ]] || { echo 'canary finding must not open an issue'; exit 1; }
for p in docker .github/workflows/server-release.yml src; do [[ -e "$here/../$p" ]] || { echo "searched path $p is missing"; exit 1; }; done
if grep -rIl -e "$canary_name" -e scan-canary "$here/../docker" "$here/../.github/workflows/server-release.yml" "$here/../src" --include='Dockerfile*' --include='*.yml' --include='*.yaml' --include='*.sh' --include='*.py' | grep .; then echo 'canary must not be in the bundle, images or release workflow'; exit 1; fi
echo 'full-scan-test: ok'
