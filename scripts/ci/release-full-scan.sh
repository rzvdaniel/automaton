#!/usr/bin/env bash
# Weekly signed-in full scan of a throwaway install (OWASP ZAP automation plan scripts/ci/zap-full-plan.yaml): the AJAX
# spider crawls Studio signed in as the install's administrator, the API is imported from the OpenAPI file and both get ZAP's
# active scan. Active scans create junk data, so this runs only against a throwaway server, never a shared one or production.
#   release-full-scan.sh --api-spec openapi.json --api-key-file FILE --password-file FILE DOMAIN ADMIN_EMAIL
# Fails on high findings, missing security headers and stack traces (scan-report.py, scan-allowlist.txt are shared with the
# release scan), and when the crawl found no Studio page that needs a signed-in user. Failing findings go to $FAILING_JSON.
set -euo pipefail
api_spec=''; key_file=''; password_file=''; short=''
while [[ "${1:-}" == --* ]]; do
    case "$1" in
        --short) short=1; shift ;;
        --api-spec) api_spec="${2:?}"; shift 2 ;;
        --api-key-file) key_file="${2:?}"; shift 2 ;;
        --password-file) password_file="${2:?}"; shift 2 ;;
        *) echo "Unknown option $1"; exit 2 ;;
    esac
done
domain="${1:?Usage: release-full-scan.sh --api-spec F --api-key-file F --password-file F DOMAIN ADMIN_EMAIL}"; email="${2:?}"
[[ -n "$short" || -s "$api_spec" ]] && [[ -s "$key_file" && -s "$password_file" ]] || { echo "::error::The OpenAPI file, API key file and password file are required"; exit 2; }
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
. "$here/zap-exit.sh"
. "$here/scan-cleanup.sh"
. "$here/scan-canary.sh"
zap_version=2.17.1
zap_image="${ZAP_IMAGE:-ghcr.io/zaproxy/zaproxy:$zap_version}"
work=$(mktemp -d); chmod 777 "$work"; mkdir "$work/home"; chmod 777 "$work/home"
trap 'scan_cleanup "$work" "$zap_image"' EXIT
key=$(tr -d '\r\n' < "$key_file"); password=$(tr -d '\r\n' < "$password_file")
[[ "$key" == ak_* ]] || { echo "::error::The API key file does not hold an API key"; exit 1; }
echo "::add-mask::$key"; echo "::add-mask::$password"

if [[ -n "$short" ]]; then
    # Short mode (#2442): only the planted weakness is attacked; the run passes when ZAP reports it.
    DOMAIN="$domain" CANARY_URL="$(canary_url "$domain")" python3 -I - "$here/zap-short-plan.yaml" "$work/plan.yaml" <<'PY'
import os, sys
text = open(sys.argv[1], encoding="utf-8").read()
canary = os.environ["CANARY_URL"]
origin = canary.split("/", 3)[0] + "//" + canary.split("/", 3)[2]
text = text.replace("__CANARY_URL__", canary).replace("__CANARY_ORIGIN_RX__", origin.replace(".", "[.]")).replace("__CANARY_ORIGIN__", origin)
open(sys.argv[2], "w", encoding="utf-8").write(text)
PY
    docker run --rm -v "$work:/zap/wrk:rw" -v "$work/home:/home/zap/.ZAP:rw" "$zap_image" zap.sh -cmd -autorun /zap/wrk/plan.yaml >"$work/zap.log" 2>&1 || true
    [[ -s "$work/full.json" ]] || { tail -n 30 "$work/zap.log" | cut -c1-400; echo "::error::The short scan produced no report"; exit 1; }
    jq -e --arg rule "$canary_rule_id" '[.site[]?.alerts[]? | select(.pluginid == $rule)] | length > 0' "$work/full.json" >/dev/null \
        || { echo "::error::The short scan did not report the canary (ZAP rule $canary_rule_id)"; exit 1; }
    echo "Short scan: the canary was reported (ZAP rule $canary_rule_id)"
    [[ -z "${GITHUB_STEP_SUMMARY:-}" ]] || echo "- Short scan: the canary was reported (ZAP rule $canary_rule_id)" >> "$GITHUB_STEP_SUMMARY"
    exit 0
fi

# Destructive endpoints never reach ZAP: out of the spec and out of every context (ZAP's exclusion alone does not stop the import's first call).
patterns=$(grep -vE '^[[:space:]]*(#|$)' "$here/api-scan-exclude.txt" | jq -R . | jq -s '. + [".*/logout.*"]')
jq --argjson rx "$patterns" '.paths |= with_entries(select(.key as $k | all($rx[]; . as $r | ($k | test("^" + $r + "$")) | not)))' "$api_spec" > "$work/openapi.json"
# ZAP's importer rejects schema names outside [a-zA-Z0-9._-] (generic types like PagedResult`1[[...]]) and stops the plan (#1928).
python3 -I - "$work/openapi.json" <<'PY'
import json, re, sys
from urllib.parse import unquote
fix = lambda n: re.sub(r"[^A-Za-z0-9._-]", "_", n)
P = "#/components/schemas/"
def walk(o):
    if isinstance(o, dict):
        return {k: (P + fix(unquote(v[len(P):])) if k == "$ref" and isinstance(v, str) and v.startswith(P) else walk(v)) for k, v in o.items()}
    if isinstance(o, list):
        return [walk(i) for i in o]
    return o
d = json.load(open(sys.argv[1], encoding="utf-8"))
d = walk(d)
if "schemas" in d.get("components", {}):
    d["components"]["schemas"] = {fix(k): v for k, v in d["components"]["schemas"].items()}
json.dump(d, open(sys.argv[1], "w", encoding="utf-8"))
PY
endpoints=$(jq '[.paths[] | keys[] | select(. == ("get","post","put","patch","delete","head","options"))] | length' "$work/openapi.json")
[[ "$endpoints" -gt 1 ]] || { echo "::error::The OpenAPI file lists $endpoints endpoints to scan; expected the whole API"; exit 1; }
DOMAIN="$domain" EXCLUDES="$patterns" CANARY_URL="$(canary_url "$domain")" python3 -I - "$here/zap-full-plan.yaml" "$work/plan.yaml" <<'PY'
import os, sys
text = open(sys.argv[1], encoding="utf-8").read()
d = os.environ["DOMAIN"]
canary = os.environ["CANARY_URL"]
origin = canary.split("/", 3)[0] + "//" + canary.split("/", 3)[2]
text = text.replace("__CANARY_URL__", canary).replace("__CANARY_ORIGIN_RX__", origin.replace(".", "[.]")).replace("__CANARY_ORIGIN__", origin)
text = text.replace("__DOMAIN_RX__", d.replace(".", "[.]")).replace("__DOMAIN__", d).replace("__EXCLUDES__", os.environ["EXCLUDES"].replace("\n", " "))
open(sys.argv[2], "w", encoding="utf-8").write(text)
PY

# Status codes of the spec's parameterless GET endpoints with the scan's key, before ZAP starts: counts only, never bodies (#2351).
jq -r 'limit(40; .paths | to_entries[] | select(.key | test("[{]") | not) | select(.value.get != null) | .key)' "$work/openapi.json" | while read -r p; do
    curl -s -o /dev/null -m 15 -w '%{http_code}\n' -H "Authorization: Bearer $key" "https://api.$domain$p"
done | sort | uniq -c | awk '{print $2, $1}' > "$work/probe.txt"
probe=$(awk '{printf "%s x %s; ", $1, $2}' "$work/probe.txt")
echo "Key probe on the API (status x requests): ${probe:-none}"
[[ -z "${GITHUB_STEP_SUMMARY:-}" ]] || printf -- '- Key probe on the API (status x requests): %s\n' "${probe:-none}" >> "$GITHUB_STEP_SUMMARY"
if [[ -s "$work/probe.txt" ]] && ! awk '$1 != 401 && $1 != 403 {found=1} END {exit !found}' "$work/probe.txt"; then
    echo "::error::The scan's API key is rejected: every probed endpoint answered 401 or 403"; exit 1
fi

rc=0
scan_started=$(date +%s)
[[ -z "${SCAN_STAGE_FILE:-}" ]] || echo not-reported > "$SCAN_STAGE_FILE"
# The credentials reach ZAP as environment variables, never in the plan file or its log.
docker run --rm -v "$work:/zap/wrk:rw" -v "$work/home:/home/zap/.ZAP:rw" -e CI_ADMIN_EMAIL="$email" -e CI_ADMIN_PASSWORD="$password" -e CI_API_KEY="$key" \
    "$zap_image" zap.sh -cmd -autorun /zap/wrk/plan.yaml >"$work/zap.log" 2>&1 || rc=$?
sed -i -e "s/$key/***/g" -e "s/$password/***/g" "$work/zap.log" 2>/dev/null || true
proof_rc=0
SCAN_STARTED_EPOCH="$scan_started" python3 -I "$here/full-scan-proof.py" --summary "$work/summary.json" --server-version "${VERSION:-unknown}" --log "$work/zap.log" --report "$work/full.json" --probe "$work/probe.txt" --zap-version "${zap_image##*:}" --canary-host "$(canary_host "$domain")" --canary-rule "$canary_rule_id" > "$work/proof.md" 2>"$work/proof.err" || proof_rc=$?
cat "$work/proof.err" >&2
cat "$work/proof.md"
[[ -z "${GITHUB_STEP_SUMMARY:-}" ]] || cat "$work/proof.md" >> "$GITHUB_STEP_SUMMARY"
# The report stays private: only the counts above and the issue link below reach the run.
publish_url=$(bash "$here/publish-full-scan-report.sh" "$work" "${VERSION:-unknown}" "$work/proof.md") || { echo "::error::The report was not stored in the private reports repository"; exit 1; }
echo "Report: private reports repository, summary issue $publish_url"
[[ -z "${GITHUB_STEP_SUMMARY:-}" ]] || printf -- '- Full report (private, owner only): %s\n' "$publish_url" >> "$GITHUB_STEP_SUMMARY"
[[ -s "$work/full.json" && -s "$work/sites.yaml" ]] || { sed -n '/Automation plan failures/,$p' "$work/zap.log" | cut -c1-400 | head -n 20; tail -n 30 "$work/zap.log" | cut -c1-400; echo "--- ZAP own log"; ls -la "$work/home" "$work" | cut -c1-200; for f in "$work"/home/*.log; do [[ -f "$f" ]] && grep -E " (ERROR|FATAL) |Exception|utomation|Shutdown|terminat" "$f" | grep -v "Failed to read message" | head -n 40 | cut -c1-400; done; echo "::error::The ZAP plan produced no report (exit $rc)"; exit 1; }
case "$(zap_exit_class "$rc")" in
    clean) ;;
    warnings) echo "The ZAP plan finished with warnings (exit $rc); reading the report" ;;
    *) tail -n 30 "$work/zap.log"; echo "::error::The ZAP plan failed (exit $rc)"; exit 1 ;;
esac

# What the crawl reached: Studio pages other than the public ones need the signed-in user.
mapfile -t routes < <(grep -oE "url: https://studio\.${domain//./\\.}[^ ]*" "$work/sites.yaml" | sed 's/^url: //' | sed -E 's#https://[^/]+##; s#[?#].*##' | sort -u)
signed_in=()
for r in "${routes[@]}"; do
    case "$r" in ''|/|/login|/terms|/privacy|/assets/*|/favicon*|/install*) ;; *) signed_in+=("$r") ;; esac
done
note="Full scan on $domain as $email: the AJAX spider found ${#routes[@]} Studio routes, ${#signed_in[@]} of them behind the sign-in; API: $endpoints endpoints from the OpenAPI file"
echo "$note"
[[ -z "${GITHUB_STEP_SUMMARY:-}" ]] || {
    printf -- '- %s\n' "$note" >> "$GITHUB_STEP_SUMMARY"
    printf -- '- Signed-in Studio routes: %s\n' "$(printf '`%s` ' "${signed_in[@]:0:20}")" >> "$GITHUB_STEP_SUMMARY"
}
[[ "${#signed_in[@]}" -gt 0 ]] || { echo "::error::The crawl found no Studio page behind the sign-in: the scan was not signed in"; exit 1; }

scan_rc=0
CI_API_KEY="$key" python3 -I "$here/scan-report.py" --recheck "python3 -I $here/sqli-repeat.py" --allowlist "$here/scan-allowlist.txt" --zap "api-full=$work/full.json" --skip-site "$(canary_host "$domain")" \
    ${FAILING_JSON:+--failing-json "$FAILING_JSON"} ${GITHUB_STEP_SUMMARY:+--summary "$GITHUB_STEP_SUMMARY"} || scan_rc=$?
[[ "$proof_rc" -eq 0 ]] || { echo "::error::A ZAP job did not run or ended on an error (see the proof block)"; exit 1; }
exit "$scan_rc"
