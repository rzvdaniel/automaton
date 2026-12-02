#!/usr/bin/env bash
# Scans a throwaway install from outside: OWASP ZAP baseline (passive) against Studio, API, store and one app, nmap for
# open ports. Fails on high findings, missing security headers and unexpected ports; lists mediums in the run summary.
#   release-scan.sh DOMAIN IP APP_URL
#   release-scan.sh --zap-only DOMAIN WEBSITE_URL   read-only look at a live site: ZAP baseline against Studio, API health,
#                                                  store and the website; no nmap, no active scan
#   release-scan.sh --api-spec openapi.json --api-key-file FILE DOMAIN IP APP_URL
#                                                  also scans every endpoint of the OpenAPI file signed in with that API key
#                                                  (zap-api-scan.py, endpoints in api-scan-exclude.txt are skipped)
#   --warn-rule ID                                 report a ZAP plugin id as a warning instead of failing (repeatable)
# Needs docker (and nmap, except with --zap-only) on the runner. Only the API scan is signed in (a CLI key of the throwaway server).
set -euo pipefail
zap_only=''; api_spec=''; api_key_file=''; warn_args=()
while [[ "${1:-}" == --* ]]; do
    case "$1" in
        --zap-only) zap_only=1; shift ;;
        --api-spec) api_spec="${2:?}"; shift 2 ;;
        --api-key-file) api_key_file="${2:?}"; shift 2 ;;
        --warn-rule) warn_args+=(--warn-rule "${2:?}"); shift 2 ;;
        *) echo "Unknown option $1"; exit 2 ;;
    esac
done
[[ -z "$api_spec" ]] || [[ -s "$api_spec" && -s "$api_key_file" ]] || { echo "::error::--api-spec needs an OpenAPI file and --api-key-file a key file"; exit 2; }
domain="${1:?Usage: release-scan.sh [--zap-only] DOMAIN IP APP_URL}"; ip="${2:?}"; app_url="${3:-}"
if [[ -n "$zap_only" ]]; then app_url="$ip"; ip=''; fi  # --zap-only DOMAIN WEBSITE_URL
[[ -n "$app_url" ]] || { echo "Usage: release-scan.sh [--zap-only] DOMAIN IP APP_URL"; exit 2; }
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
zap_image="${ZAP_IMAGE:-ghcr.io/zaproxy/zaproxy:stable}"
work=$(mktemp -d); chmod 777 "$work"
trap 'rm -rf "$work"' EXIT

# Pull the image once before starting parallel containers so they do not race on docker pull.
docker image inspect "$zap_image" >/dev/null 2>&1 || docker pull -q "$zap_image" >/dev/null

# The throwaway server's DNS records were just created: the runner's resolver can still answer "Name or service not known"
# (the failed run 46501639521 had no report for any target). Pin the hosts to the server IP so ZAP does not depend on it.
host_args=()
if [[ -n "$ip" ]]; then
    app_host="${app_url#*://}"; app_host="${app_host%%[/:]*}"
    for h in "studio.$domain" "api.$domain" "store.$domain" "$app_host"; do host_args+=(--add-host "$h:$ip"); done
fi
# zap-retry:begin
# ZAP sometimes exits without writing a report (#2017); run that one scan once more in the same run. A second miss stays a miss.
run_zap_with_retry() { # run_zap_with_retry REPORT LOG COMMAND...: the command's exit code, from the last try
    local report="$1" log="$2" rc=0; shift 2
    "$@" >"$log" 2>&1 || rc=$?
    if [[ ! -s "$report" ]]; then
        echo "ZAP produced no report (exit $rc); running that scan once more." >&2
        rc=0; "$@" >"$log" 2>&1 || rc=$?
    fi
    return "$rc"
}
# zap-retry:end

nmap_args=(); nmap_pid=''
if [[ -z "$zap_only" ]]; then
    nmap -Pn -p- --open -T4 -oG "$work/nmap.gnmap" "$ip" >/dev/null &
    nmap_pid=$!
    nmap_args=(--nmap "$work/nmap.gnmap")
fi

zap_args=(); zap_targets=("https://studio.$domain/" "https://api.$domain/health" "https://store.$domain/" "$app_url"); zap_pids=()
for idx in "${!zap_targets[@]}"; do
    i=$((idx + 1))
    target="${zap_targets[$idx]}"
    # Exit codes 1 and 2 only mean alerts were raised; the report decides. Anything else is a scan error.
    run_zap_with_retry "$work/z$i.json" "$work/z$i.log" docker run --rm ${host_args[@]+"${host_args[@]}"} -v "$work:/zap/wrk:rw" "$zap_image" zap-baseline.py -t "$target" -J "z$i.json" -m 2 -I &
    zap_pids+=($!)
done

api_pid=''; api_note=''; key=''
if [[ -n "$api_spec" ]]; then
    # Destructive endpoints never reach ZAP: drop them from the spec (ZAP's own exclude list does not stop the import's first call).
    patterns=$(grep -vE '^[[:space:]]*(#|$)' "$here/api-scan-exclude.txt" | jq -R . | jq -s .)
    jq --argjson rx "$patterns" '.paths |= with_entries(select(.key as $k | all($rx[]; . as $r | ($k | test("^" + $r + "$")) | not)))' \
        "$api_spec" > "$work/openapi.json"
    endpoints=$(jq '[.paths[] | keys[] | select(. == ("get","post","put","patch","delete","head","options"))] | length' "$work/openapi.json")
    all_endpoints=$(jq '[.paths[] | keys[] | select(. == ("get","post","put","patch","delete","head","options"))] | length' "$api_spec")
    [[ "$endpoints" -gt 1 ]] || { echo "::error::The OpenAPI file lists $endpoints endpoints to scan; expected the whole API"; exit 1; }
    key=$(tr -d '\r\n' < "$api_key_file")
    [[ "$key" == ak_* ]] || { echo "::error::The API key file does not hold an API key"; exit 1; }
    echo "::add-mask::$key"
    zopts=(-config 'replacer.full_list(0).description=ci-auth' -config 'replacer.full_list(0).enabled=true'
        -config 'replacer.full_list(0).matchtype=REQ_HEADER' -config 'replacer.full_list(0).matchstr=Authorization'
        -config 'replacer.full_list(0).regex=false' -config "replacer.full_list(0).replacement=Bearer $key" -config scanner.maxScanDurationInMins=15)
    n=0
    while IFS= read -r rx; do
        [[ -z "$rx" || "$rx" == \#* ]] && continue
        zopts+=(-config "globalexcludeurl.url_list.url($n).regex=$rx" -config "globalexcludeurl.url_list.url($n).enabled=true"); n=$((n + 1))
    done < "$here/api-scan-exclude.txt"
    # -T: at most 15 minutes of scanning; -I: alerts do not fail the script, the report decides.
    run_zap_with_retry "$work/zapi.json" "$work/zapi.log" docker run --rm ${host_args[@]+"${host_args[@]}"} -v "$work:/zap/wrk:rw" "$zap_image" zap-api-scan.py -t /zap/wrk/openapi.json -f openapi -O "https://api.$domain" \
        -J zapi.json -T 15 -I -z "$(printf '%q ' "${zopts[@]}")" &
    api_pid=$!
    api_note="API scan: $endpoints of $all_endpoints endpoints in the OpenAPI file scanned signed in with a CLI key (the rest are destructive, see api-scan-exclude.txt)"
fi

scan_failed=0
if [[ -n "$nmap_pid" ]]; then
    wait "$nmap_pid" || { echo "::error::nmap scan failed"; scan_failed=1; }
fi
for idx in "${!zap_targets[@]}"; do
    i=$((idx + 1))
    target="${zap_targets[$idx]}"
    rc=0
    wait "${zap_pids[$idx]}" || rc=$?
    if [[ ! -s "$work/z$i.json" ]]; then
        tail -n 20 "$work/z$i.log"
        echo "::error::ZAP produced no report for $target (exit $rc)"
        scan_failed=1
    else
        zap_args+=(--zap "$target=$work/z$i.json")
    fi
done
if [[ -n "$api_pid" ]]; then
    rc=0
    wait "$api_pid" || rc=$?
    sed -i "s/$key/***/g" "$work/zapi.log"
    if [[ ! -s "$work/zapi.json" ]]; then
        tail -n 20 "$work/zapi.log"
        echo "::error::ZAP API scan produced no report (exit $rc)"
        scan_failed=1
    else
        zap_args+=(--zap "api-spec=$work/zapi.json")
        echo "$api_note"
        [[ -z "${GITHUB_STEP_SUMMARY:-}" ]] || printf -- '- %s\n' "$api_note" >> "$GITHUB_STEP_SUMMARY"
    fi
fi
(( scan_failed == 0 )) || exit 1
python3 -I "$here/scan-report.py" --allowlist "$here/scan-allowlist.txt" "${nmap_args[@]}" "${zap_args[@]}" "${warn_args[@]}" \
    ${GITHUB_STEP_SUMMARY:+--summary "$GITHUB_STEP_SUMMARY"}
