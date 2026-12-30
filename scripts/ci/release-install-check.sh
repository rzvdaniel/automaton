#!/usr/bin/env bash
# Installs one Automaton server release on a throwaway Hetzner server and checks it by script, then deletes it.
#   release-install-check.sh fresh            install $VERSION, run the checks
#   release-install-check.sh upgrade          install $PREVIOUS, update to $VERSION with the CLI, run the checks again
#   release-install-check.sh restore          install $VERSION, create an app and a backup, rebuild the same server with
#                                             a fresh install, restore the backup there with its key, check user, app and app data
#   release-install-check.sh all              the three in one run on ONE server: upgrade $PREVIOUS to $VERSION and scan, back up,
#                                             rebuild (hcloud server rebuild), fresh install and scan, destructive checks (destructive-checks.sh,
#                                             #1817), restore, check, delete
#   release-install-check.sh fullscan        install $VERSION, run the checks, then the weekly signed-in full ZAP scan (release-full-scan.sh,
#                                             active scan: junk data, so only here on a throwaway server); needs API_SPEC
#   release-install-check.sh sweep            delete leftover automaton-ci servers, SSH keys and DNS records older than $MAX_AGE_MINUTES (default 240); fails if any
#   release-install-check.sh --only <steps> --target <domain>
#                                             run only the named steps against an already installed test server
#                                             (skips install and teardown; never runs install, upgrade or restore).
#                                             Steps: install, upgrade, smoke, scan, restore, restorecheck, data, runner, email, schedules, secrets, twofactor, api
# Environment: DEPTH=quick|full (default full; quick skips the ZAP scans and destructive checks, #2090), HCLOUD_TOKEN (project "automaton-ci" only), CLOUDFLARE_DNS_TOKEN (Zone.DNS edit on the test domain only),
# API_SPEC (path of the release's openapi.json: the fresh scan also scans the whole API signed in), VERSION / PREVIOUS (X.Y.Z), optional CI_DOMAIN (automatontest.fyi), CI_EMAIL, SERVER_TYPES ("cx23 cpx12"),
# LOCATIONS ("nbg1 fsn1 hel1"), CI_TLS_CERT / CI_TLS_KEY (PEM of the wildcard for *.ci.$CI_DOMAIN and *.apps.ci.$CI_DOMAIN, from
# ci-certificate.yml: installs with --tls-mode custom on the fixed ci names and asks Let's Encrypt for nothing; an installer
# that predates custom mode, or no certificate, falls back to one Let's Encrypt sub-domain per run), RUN_ID, RESTORE_WRONG_KEY=1 (restore mode: use a wrong key, the job must fail), UPGRADE_REMOVE_MARKER=1 (upgrade/all mode: remove the upgrade marker before reading it back, the job must fail). Secrets are never printed; the administrator password is generated here and
# lives only in a variable and a root-only file on the throwaway server.
set -euo pipefail

run_start=$SECONDS
current_step=''
current_step_start=0
step_timings=()
step_seconds=()

format_duration() {
    local secs="$1"
    if (( secs >= 60 )); then
        printf '%dm %02ds' $((secs / 60)) $((secs % 60))
    else
        printf '%ds' "$secs"
    fi
}

record_step_timing() {
    if [[ -n "$current_step" ]]; then
        local elapsed=$(( SECONDS - current_step_start ))
        step_timings+=("$current_step|$(format_duration "$elapsed")")
        step_seconds+=("$current_step|$elapsed")
    fi
}

step() {
    record_step_timing
    current_step="$*"
    current_step_start=$SECONDS
    printf '\n== %s\n' "$*"
}
fail() { printf '::error::%s\n' "$*" >&2; exit 1; }
post_backup_run() {
    local out code body deadline=$(( SECONDS + 600 ))
    while :; do
        out=$(curl -sS -o - -w '\n%{http_code}' -X POST "$@") || return 1
        code=${out##*$'\n'}
        body=${out%$'\n'*}
        if [[ $code == 2* ]]; then
            printf '%s' "$body"
            return 0
        fi
        if [[ $code == 409 && $body == *'already running'* ]] && (( SECONDS < deadline )); then
            sleep "${BACKUP_WAIT_SECONDS:-15}"
            continue
        fi
        echo "The server answered HTTP $code: $body" >&2
        return 1
    done
}
app_id_by_name() { jq -r --arg n "$1" '[.apps[] | select((.name // .Name) == $n)][0] | (.id // .Id) // empty' <<< "$2"; }
restorer_log_tail() {
    remote 'for c in $(docker ps -aq --filter name=automaton-self-hosted); do docker logs --tail 60 "$c" 2>&1 | grep -viE "password|secret|token|key|authorization"; done' || true
}
post_app_restore() {
    local kind=$1 name=$2 id=$3 out code
    echo "Storage restore: restoring the $kind app '$name' ($id)"
    out=$(curl -sS --max-time "${RESTORE_WAIT_SECONDS:-600}" -o - -w '\n%{http_code}' -X POST "${@:4}" -H 'Content-Type: application/json' -d '{"source":"storage"}') || {
        echo "Storage restore: the $kind app '$name' ($id) did not answer within ${RESTORE_WAIT_SECONDS:-600} seconds; the Runner log follows" >&2
        restorer_log_tail >&2
        return 1
    }
    code=${out##*$'\n'}
    [[ $code == 2* ]] && return 0
    echo "Storage restore: the server answered HTTP $code for '$name' ($id): ${out%$'\n'*}" >&2
    return 1
}
summary() { if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then printf '%s\n' "$*" >> "$GITHUB_STEP_SUMMARY"; fi; }

write_timing_summary() {
    record_step_timing
    current_step=''
    (( ${#step_timings[@]} > 0 )) || return 0
    local total=$(( SECONDS - run_start ))
    summary ""
    summary "#### Step timings ($mode)"
    summary "| Step | Duration |"
    summary "| --- | --- |"
    local entry name dur
    for entry in "${step_timings[@]}"; do
        name="${entry%|*}"
        dur="${entry##*|}"
        summary "| $name | $dur |"
    done
    summary "| **Total** | **$(format_duration "$total")** |"
    write_timing_file "$total"
}

write_timing_file() {
    [[ -n "${TIMING_FILE:-}" ]] || return 0
    local entry
    for entry in "${step_seconds[@]}"; do printf '%s\t%s\n' "${entry%|*}" "${entry##*|}"; done \
        | jq -Rn --arg depth "$DEPTH" --arg mode "$mode" --argjson total "$1" \
            '{depth: $depth, mode: $mode, total: $total, steps: [inputs | split("\t") | {name: .[0], seconds: (.[1] | tonumber)}]}' > "$TIMING_FILE" || true
}

# step-selection:begin
VALID_STEPS=(install upgrade smoke scan restore restorecheck data runner email schedules secrets twofactor api)
TARGET_FORBIDDEN_STEPS=(install upgrade restore)
ONLY_STEPS=()
TARGET_DOMAIN=''
# DEPTH=quick (#2090) skips the ZAP scans and the destructive checks (the nightly run covers them); full (default) runs everything.
DEPTH="${DEPTH:-full}"
depth_is_full() { [[ "$DEPTH" == full ]]; }
# restore-depth:begin
# Backup and restore run in the nightly full check (#2090) and whenever mode restore is asked for.
with_restore() { [[ "$mode" == restore || "${RESTORE_WRONG_KEY:-}" == 1 ]] || depth_is_full; }
# restore-depth:end
SKIPPED_BY_DEPTH='the ZAP baseline and signed-in API scans, the destructive checks and the server backup restore'

normalize_target() {
    local t="${1,,}"
    t="${t#https://}"
    t="${t#http://}"
    t="${t%%/*}"
    t="${t#studio.}"
    t="${t#api.}"
    printf '%s\n' "$t"
}

is_valid_step() {
    local needle="$1" s
    for s in "${VALID_STEPS[@]}"; do
        [[ "$s" == "$needle" ]] && return 0
    done
    return 1
}

step_selected() {
    local needle="$1" s
    (( ${#ONLY_STEPS[@]} == 0 )) && return 0
    for s in "${ONLY_STEPS[@]}"; do
        [[ "$s" == "$needle" ]] && return 0
    done
    return 1
}

parse_step_selection() {
    local only_csv="$1" target="$2" only_seen="${3:-0}" target_seen="${4:-0}"
    ONLY_STEPS=()
    TARGET_DOMAIN=''
    if [[ -n "$target" || "$target_seen" == 1 ]]; then
        TARGET_DOMAIN=$(normalize_target "$target")
        [[ -n "$TARGET_DOMAIN" ]] || { fail "Empty --target value"; return 1; }
    fi
    if [[ -n "$only_csv" || "$only_seen" == 1 ]]; then
        local IFS=',' raw step_name
        local -a parts=()
        read -r -a parts <<< "$only_csv"
        for raw in "${parts[@]}"; do
            step_name="${raw// /}"
            [[ -n "$step_name" ]] || continue
            if ! is_valid_step "$step_name"; then
                fail "Unknown step '$step_name'. Valid steps: ${VALID_STEPS[*]}" || return 1
                return 1
            fi
            ONLY_STEPS+=("$step_name")
        done
        if (( ${#ONLY_STEPS[@]} == 0 )); then
            fail "--only requires at least one step name. Valid steps: ${VALID_STEPS[*]}" || return 1
            return 1
        fi
    fi
    if [[ -n "$TARGET_DOMAIN" ]]; then
        if (( ${#ONLY_STEPS[@]} == 0 )); then
            fail "--target requires --only <steps> (e.g. --only smoke --target $TARGET_DOMAIN)" || return 1
            return 1
        fi
        local forbidden s
        for s in "${ONLY_STEPS[@]}"; do
            for forbidden in "${TARGET_FORBIDDEN_STEPS[@]}"; do
                if [[ "$s" == "$forbidden" ]]; then
                    fail "Step '$s' is refused with --target (never run $s against an existing server)" || return 1
                    return 1
                fi
            done
        done
    elif (( ${#ONLY_STEPS[@]} > 0 )); then
        fail "--only requires --target <domain> (throwaway modes run the full check)" || return 1
        return 1
    fi
    return 0
}
# step-selection:end

mode=''
only_arg=''
target_arg=''
only_seen=0
target_seen=0
while (( $# > 0 )); do
    case "$1" in
        --only)
            (( $# >= 2 )) || fail '--only requires a comma-separated list of step names'
            only_arg="$2"
            only_seen=1
            shift 2
            ;;
        --only=*)
            only_arg="${1#--only=}"
            only_seen=1
            shift
            ;;
        --target)
            (( $# >= 2 )) || fail '--target requires a server domain'
            target_arg="$2"
            target_seen=1
            shift 2
            ;;
        --target=*)
            target_arg="${1#--target=}"
            target_seen=1
            shift
            ;;
        -h|--help)
            echo "Usage: release-install-check.sh [fresh|upgrade|restore|all|fullscan|sweep] [--only <steps> --target <domain>]"
            echo "Valid steps: ${VALID_STEPS[*]}"
            exit 0
            ;;
        -*)
            fail "Unknown option: $1"
            ;;
        *)
            [[ -z "$mode" ]] || fail "Unexpected argument: $1"
            mode="$1"
            shift
            ;;
    esac
done

parse_step_selection "$only_arg" "$target_arg" "$only_seen" "$target_seen"
if [[ -n "$TARGET_DOMAIN" ]]; then
    [[ -z "$mode" ]] || fail "Cannot combine mode '$mode' with --target (use --only <steps> --target <domain>)"
    mode='target'
elif [[ -z "$mode" ]]; then
    fail 'Usage: release-install-check.sh fresh|upgrade|restore|all|fullscan|sweep | --only <steps> --target <domain>'
fi

[[ "$DEPTH" == quick || "$DEPTH" == full ]] || fail "DEPTH must be quick or full, not '$DEPTH'"
if ! depth_is_full; then
    summary "- Depth quick: skipped $SKIPPED_BY_DEPTH; the weekly full run covers them."
fi

zone_name="${CI_DOMAIN:-automatontest.fyi}"
# One sub-domain per run and mode: Let's Encrypt allows five certificates a week for the same set of names, and every
# throwaway install asks for new ones.
domain="${mode:0:1}${RUN_ID:-local}-$$.$zone_name"
domain="${domain,,}"
email="${CI_EMAIL:-admin@$zone_name}"
types="${SERVER_TYPES:-cx23 cpx12}"
locations="${LOCATIONS:-nbg1 fsn1 hel1}"
run_id="${RUN_ID:-local-$$}"
label='automaton-ci=true'
names=(api studio store apps '*.apps')
[[ "$mode" != fullscan ]] || names+=(canary)

# report_download FILE VERSION: tell Head Counter about one release download of ours (automaton#1802), so GitHub's public
# count minus ours is other people's. Silent when HEAD_COUNTER_URL or HEAD_COUNTER_TOKEN is unset; never fails the run.
report_download() {
    [[ -n "${HEAD_COUNTER_URL:-}" && -n "${HEAD_COUNTER_TOKEN:-}" ]] || return 0
    jq -n --arg f "$1" --arg v "$2" '{file:$f,version:$v,source:"install-check"}' |
        curl -fsS -m 10 -o /dev/null "${HEAD_COUNTER_URL%/}/ours" --oauth2-bearer "$HEAD_COUNTER_TOKEN" \
            -H 'Content-Type: application/json' --data-binary @- 2>/dev/null || true
}


cf() { # cf METHOD PATH [json]
    curl -fsS -X "$1" "https://api.cloudflare.com/client/v4/$2" -H "Authorization: Bearer $CLOUDFLARE_DNS_TOKEN" \
        -H 'Content-Type: application/json' ${3:+--data "$3"}
}

# sweep: delete every automaton-ci=true server older than MAX_AGE_MINUTES (default 240; the longest job times out at 210),
# its automaton-ci-<run>- SSH keys and the DNS records that point at its address, then exit 1 so the owner hears of it.
# Servers without the label are never listed. A clean sweep prints "no leftovers" and exits 0.
sweep() {
    local cutoff id created name ip run zone key rec removed=0 servers keys run_keys recs
    cutoff=$(date -u -d "-${MAX_AGE_MINUTES:-240} minutes" +%s)
    zone=$(cf GET "zones?name=$zone_name" | jq -r '.result[0].id // empty')
    # Read the lists into variables first: a failing hcloud (bad token, outage) must fail the run, not look like "no leftovers".
    servers=$(hcloud server list -l "$label" -o json | jq -r '.[] | "\(.id) \(.created) \(.public_net.ipv4.ip // "-") \(.name)"')
    while read -r id created ip name; do
        [[ -n "$id" ]] || continue
        (( $(date -u -d "$created" +%s) < cutoff )) || continue
        echo "Leftover server $name (id $id, created $created)"
        if [[ -n "$zone" && -n "$ip" && "$ip" != - ]]; then
            recs=$(cf GET "zones/$zone/dns_records?type=A&content=$ip&per_page=100" | jq -r '.result[].id')
            for rec in $recs; do
                cf DELETE "zones/$zone/dns_records/$rec" >/dev/null && echo "  deleted DNS record $rec"
            done
        fi
        if [[ "$name" == automaton-ci-* ]]; then
            run=${name#automaton-ci-}; run=${run%-*}
            run_keys=$(hcloud ssh-key list -l "$label" -o json | jq -r --arg r "automaton-ci-$run-" '.[] | select(.name | startswith($r)) | .id')
            for key in $run_keys; do
                hcloud ssh-key delete "$key" && echo "  deleted SSH key $key"
            done
        fi
        hcloud server delete "$id" && echo "  deleted server $id"
        summary "- Deleted server \`$name\` created $created"
        removed=$((removed + 1))
    done <<< "$servers"
    # SSH keys whose server is already gone (re-listed after server cleanup so deleted keys are not deleted twice)
    keys=$(hcloud ssh-key list -l "$label" -o json | jq -r '.[] | "\(.id) \(.created) \(.name)"')
    while read -r id created name; do
        [[ -n "$id" ]] || continue
        (( $(date -u -d "$created" +%s) < cutoff )) || continue
        hcloud ssh-key delete "$id" && echo "Leftover SSH key $name deleted"
        summary "- Deleted SSH key \`$name\`"
        removed=$((removed + 1))
    done <<< "$keys"
    if (( removed == 0 )); then echo "no leftovers"; summary "no leftovers"; return 0; fi
    fail "Deleted $removed leftover CI resources (listed above): a run left them behind"
}
if [[ "$mode" == sweep ]]; then sweep; exit 0; fi

read_account_env_var() {
    local file="$1" key="$2" line=''
    [[ -f "$file" ]] || return 1
    line=$(grep -m1 "^${key}=" "$file" 2>/dev/null || true)
    [[ -n "$line" ]] || return 1
    line="${line#*=}"
    line="${line%$'\r'}"
    printf '%s' "$line"
}

run_target_steps() {
    domain="$TARGET_DOMAIN"
    work=$(mktemp -d)
    trap 'rm -rf -- "${work:-}"' EXIT
    local repo_root s accounts_file smoke_email smoke_password smoke_out target_ip
    repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
    accounts_file="${AUTOMATON_TEST_ACCOUNTS:-$HOME/.config/automaton-test/accounts.env}"
    code() { curl -s -o /dev/null -w '%{http_code}' "$1" || true; }

    for s in "${ONLY_STEPS[@]}"; do
        case "$s" in
            smoke)
                step "Checks (target $domain)"
                [[ "$(code "https://api.$domain/health")" == 200 ]] || fail "target $domain: API health is not 200"
                [[ "$(code "https://api.$domain/api/install/status")" == 200 ]] || fail "target $domain: API install status is not 200"
                [[ "$(code "https://studio.$domain/")" == 200 ]] || fail "target $domain: Studio is not 200"
                smoke_email="${AUTOMATON_TEST_ADMIN_EMAIL:-$(read_account_env_var "$accounts_file" AUTOMATON_TEST_ADMIN_EMAIL || true)}"
                smoke_password="${AUTOMATON_TEST_ADMIN_PASSWORD:-$(read_account_env_var "$accounts_file" AUTOMATON_TEST_ADMIN_PASSWORD || true)}"
                [[ -n "$smoke_email" && -n "$smoke_password" ]] \
                    || fail "target $domain: set AUTOMATON_TEST_ADMIN_EMAIL and AUTOMATON_TEST_ADMIN_PASSWORD or provide $accounts_file"
                step "Studio browser smoke check (target $domain)"
                smoke_out="${STUDIO_SMOKE_DIR:-$work/studio-smoke}/target"
                mkdir -p "$smoke_out"
                (
                    cd "$repo_root/src/automaton-studio-vue"
                    AUTOMATON_TEST_ACCOUNTS="$accounts_file" \
                    AUTOMATON_TEST_STUDIO_URL="https://studio.$domain" \
                    AUTOMATON_TEST_ADMIN_EMAIL="$smoke_email" \
                    AUTOMATON_TEST_ADMIN_PASSWORD="$smoke_password" \
                    AUTOMATON_SMOKE_DIR="$smoke_out" \
                    STUDIO_SMOKE_BREAK_APPS="${STUDIO_SMOKE_BREAK_APPS:-}" \
                        npm run smoke
                ) || fail "target $domain: Studio browser smoke check failed (see the lines above)"
                summary "- target $domain: Studio browser smoke check passed"
                echo "Checks passed (target $domain)"
                ;;
            scan)
                if ! depth_is_full; then
                    summary "- target $domain: scan skipped (depth quick)"
                    continue
                fi
                step "External scan (target $domain)"
                target_ip=$(getent ahostsv4 "studio.$domain" 2>/dev/null | awk 'NR==1{print $1}' || true)
                [[ -n "$target_ip" ]] || fail "target $domain: could not resolve IPv4 address for studio.$domain"
                bash "$(dirname "${BASH_SOURCE[0]}")/release-scan.sh" --warn-rule 40018 "$domain" "$target_ip" "https://apps.$domain/" \
                    || fail "The external scan found problems (see the summary above)"
                summary "- target $domain: scan passed"
                ;;
            api)
                step "Probe (api)"
                [[ "$(code "https://api.$domain/health")" == 200 ]] || fail "target $domain: API health is not 200"
                [[ "$(code "https://api.$domain/api/install/status")" == 200 ]] || fail "target $domain: API install status is not 200"
                [[ -f "$repo_root/scripts/ci/probes/api.sh" ]] \
                    || fail "target $domain: probe script scripts/ci/probes/api.sh not found"
                TARGET_DOMAIN="$domain" bash "$repo_root/scripts/ci/probes/api.sh" \
                    || fail "target $domain: api probe failed"
                summary "- target $domain: api probe passed"
                echo "Checks passed (api)"
                ;;
            data|runner|email|schedules|secrets)
                step "Probe ($s)"
                [[ -f "$repo_root/scripts/ci/probes/$s.sh" ]] \
                    || fail "target $domain: probe script scripts/ci/probes/$s.sh not found"
                TARGET_DOMAIN="$domain" bash "$repo_root/scripts/ci/probes/$s.sh" \
                    || fail "target $domain: $s probe failed"
                summary "- target $domain: $s probe passed"
                echo "Checks passed ($s)"
                ;;
        esac
    done
    summary "- target ($domain): passed"
    echo "All checks passed (target $domain)"
}

if [[ -n "$TARGET_DOMAIN" ]]; then
    run_target_steps
    exit 0
fi

[[ "$mode" == fresh || "$mode" == upgrade || "$mode" == restore || "$mode" == all || "$mode" == fullscan ]] || fail "Unknown mode $mode"

work=$(mktemp -d); server_id=''; ssh_key_id=''; ip=''; zone_id=''; extra_domains=(); zap_pull_pid=''
ssh_opts=(-i "$work/key" -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o LogLevel=ERROR -o ConnectTimeout=15 -o ServerAliveInterval=30 -o ServerAliveCountMax=10)
remote() { ssh "${ssh_opts[@]}" "root@$ip" "$@"; }

dns_delete() {
    [[ -n "$zone_id" ]] || return 0
    local name id d
    for d in "$domain" "${extra_domains[@]}"; do
        for name in "${names[@]}"; do
            for id in $(cf GET "zones/$zone_id/dns_records?type=A&name=$name.$d" | jq -r '.result[].id'); do
                cf DELETE "zones/$zone_id/dns_records/$id" >/dev/null || true
            done
        done
    done
}
cleanup() {
    set +e
    step 'Cleanup'
    [[ -n "$zap_pull_pid" ]] && kill "$zap_pull_pid" 2>/dev/null || true
    [[ -n "${probe_pid:-}" ]] && kill "$probe_pid" 2>/dev/null || true
    [[ -n "$server_id" ]] && hcloud server delete "$server_id"
    [[ -n "$ssh_key_id" ]] && hcloud ssh-key delete "$ssh_key_id"
    dns_delete
    rm -rf "$work"
    write_timing_summary
}
trap cleanup EXIT

first="$VERSION"; [[ "$mode" == upgrade || "$mode" == all ]] && first="${PREVIOUS:?PREVIOUS is required for upgrade}"
for v in "$first" "$VERSION"; do [[ "$v" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][a-zA-Z0-9.-]+)?$ ]] || fail "Bad version $v"; done
tag="server-v$first"

use_bundle=false
if [[ -n "${BUNDLE_ARCHIVE:-}" ]]; then
    [[ -f "$BUNDLE_ARCHIVE" && -f "${BUNDLE_CHECKSUM:-}" ]] || fail 'BUNDLE_ARCHIVE and BUNDLE_CHECKSUM must both exist'
    [[ -z "${CLI_BINARY:-}" || -x "$CLI_BINARY" ]] || fail 'CLI_BINARY must be executable when set'
    use_bundle=true
fi
first_from_bundle=false
if $use_bundle && [[ "$mode" != upgrade && "$mode" != all ]]; then
    first_from_bundle=true
fi

tls_args=''; write_files=''
# Read the whole installer first: "curl | grep -q" fails under pipefail when grep stops at the first match.
if $first_from_bundle; then
    first_installer='--cert-file'
else
    first_installer=$(curl -fsSL "https://github.com/rzvdaniel/automaton/releases/download/$tag/install-automaton.sh" || true)
fi
if [[ -n "${CI_TLS_CERT:-}" && -n "${CI_TLS_KEY:-}" && "$first_installer" == *--cert-file* ]]; then
    domain="${CI_SUB:-ci}.$zone_name"
    tls_args='--tls-mode custom --cert-file /root/ci-cert.pem --key-file /root/ci-key.pem'
    # The certificate is for this throwaway server only; user data of a server in the CI project dies with it.
    write_files=$(printf 'write_files:\n  - path: /root/ci-cert.pem\n    permissions: "0644"\n    encoding: b64\n    content: %s\n  - path: /root/ci-key.pem\n    permissions: "0600"\n    encoding: b64\n    content: %s\n' \
        "$(printf '%s' "$CI_TLS_CERT" | base64 -w0)" "$(printf '%s' "$CI_TLS_KEY" | base64 -w0)")
    echo "Installing with the CI certificate (--tls-mode custom) on $domain"
else
    echo "Installing with Let's Encrypt on $domain (no CI certificate, or the release predates --tls-mode custom)"
fi

make_user_data() { # make_user_data TAG DOMAIN FILE: cloud-config that installs the release; also puts our SSH key on the server (a rebuild does not)
    cat > "$3" <<YAML
#cloud-config
disable_root: false  # lets the key below reach root; do not remove
ssh_authorized_keys:
  - $(cat "$work/key.pub")
$write_files
runcmd:
  - curl -fL https://github.com/rzvdaniel/automaton/releases/download/$1/install-automaton.sh -o /root/install-automaton.sh
  - bash /root/install-automaton.sh --version $1 --unattended --domain $2 --email $email --admin-email $email $tls_args
YAML
}

make_user_data_ssh() { # make_user_data_ssh FILE: cloud-config that only adds our SSH key and CI TLS files (bundle is copied over SSH)
    cat > "$1" <<YAML
#cloud-config
disable_root: false  # lets the key below reach root; do not remove
ssh_authorized_keys:
  - $(cat "$work/key.pub")
$write_files
YAML
}

install_from_bundle() {
    scp "${ssh_opts[@]}" "$BUNDLE_ARCHIVE" "root@$ip:/root/automaton-server.tar.gz" >/dev/null
    scp "${ssh_opts[@]}" "$BUNDLE_CHECKSUM" "root@$ip:/root/automaton-server.tar.gz.sha256" >/dev/null
    remote "bash -s" <<REMOTE || { on_failure; fail "Install of $VERSION from bundle failed"; }
set -euo pipefail
cd /root
sha256sum -c automaton-server.tar.gz.sha256
rm -rf /root/automaton-server
tar -xzf automaton-server.tar.gz -C /root
bash /root/automaton-server/install.sh --unattended --domain '$domain' --email '$email' --admin-email '$email' $tls_args
REMOTE
}

install_cli_binary() {
    [[ -n "${CLI_BINARY:-}" ]] || return 0
    scp "${ssh_opts[@]}" "$CLI_BINARY" "root@$ip:/root/automaton-ci-cli" >/dev/null
    remote 'install -d -m 0755 "$HOME/.local/bin" && install -m 0755 /root/automaton-ci-cli "$HOME/.local/bin/automaton" && rm -f /root/automaton-ci-cli'
}

# Pre-pull the ZAP image in the background while the throwaway server boots so the first scan starts immediately.
if [[ "$mode" != restore ]] && depth_is_full && command -v docker >/dev/null 2>&1; then
    docker pull -q "${ZAP_IMAGE:-ghcr.io/zaproxy/zaproxy:stable}" >/dev/null 2>&1 &
    zap_pull_pid=$!
fi

step "Create the server ($mode, install $($first_from_bundle && printf 'bundle %s' "$VERSION" || printf '%s' "$tag"))"
ssh-keygen -q -t ed25519 -N '' -f "$work/key"
ssh_key_id=$(hcloud ssh-key create --name "automaton-ci-$run_id-$mode" --public-key-from-file "$work/key.pub" --label "$label" -o json | jq -r '.ssh_key.id')
if $first_from_bundle; then
    make_user_data_ssh "$work/user-data"
else
    make_user_data "$tag" "$domain" "$work/user-data"
fi
server_type=''; location=''
for t in $types; do
    for l in $locations; do
        if out=$(hcloud server create --name "automaton-ci-$run_id-$mode" --type "$t" --location "$l" --image ubuntu-24.04 \
                --ssh-key "$ssh_key_id" --user-data-from-file "$work/user-data" --label "$label" --label "run=$run_id" --label "part=$mode" -o json 2>"$work/err"); then
            server_id=$(jq -r '.server.id' <<< "$out"); ip=$(jq -r '.server.public_net.ipv4.ip' <<< "$out")
            server_type="$t"; location="$l"; break 2
        fi
        echo "Could not create $t in $l: $(head -c 300 "$work/err")"
    done
done
[[ -n "$server_id" ]] || fail "No server could be created from types: $types in locations: $locations"
echo "Running on $server_type in $location"
$first_from_bundle || report_download install-automaton.sh "${tag#server-v}"
summary "- $mode: server type \`$server_type\`, location \`$location\`"

point_dns() { # the names of $domain to $ip, after deleting what is there
    step 'DNS'
    zone_id=$(cf GET "zones?name=$zone_name" | jq -r '.result[0].id // empty')
    [[ -n "$zone_id" ]] || fail "Zone $zone_name not found for the Cloudflare token"
    dns_delete
    for name in "${names[@]}"; do
        cf POST "zones/$zone_id/dns_records" "$(jq -n --arg n "$name.$domain" --arg ip "$ip" '{type:"A",name:$n,content:$ip,ttl:60,proxied:false}')" >/dev/null
    done
}
point_dns

low_memory_note() {
    [[ "$server_type" == cpx12 ]] || return 0
    if remote 'dmesg 2>/dev/null | grep -qiE "out of memory|oom-kill|killed process"; grep -qiE "out of memory|Killed" /var/log/automaton-install.log 2>/dev/null' 2>/dev/null; then
        echo "::error::This looks like lack of memory: the cpx12 server (2 GB RAM) ran out of memory."
    fi
}
on_failure() {
    echo "--- last lines of the install log (it holds no secrets)"
    remote "tail -n 40 /var/log/automaton-install.log | grep -viE 'token|secret|password|key|link|code='" 2>/dev/null || true
    low_memory_note
    remote 'echo "--- holder of /run/lock/automaton-install.lock"; (lslocks 2>/dev/null | grep -F automaton-install.lock) || fuser -v /run/lock/automaton-install.lock 2>&1 || echo "no process holds it now"' 2>/dev/null || true
}

# healthy-wait:begin
install_gave_up() { # the install stopped on a failed image download (#2014): no point waiting for health
    remote "grep -q 'image download failed after' /var/log/automaton-install.log" 2>/dev/null
}
wait_healthy() { # until the API answers; stops at once when the install gave up, else after 45 minutes
    local deadline=$(( $(date +%s) + ${HEALTHY_WAIT_SECONDS:-2700} )) n=0
    until [[ "$(curl -s -o /dev/null -w '%{http_code}' "https://api.$domain/health" || true)" == 200 ]]; do
        if (( ++n % ${GAVE_UP_CHECK_EVERY:-6} == 0 )) && install_gave_up; then
            on_failure; fail 'image download failed: the install could not pull the images after 3 tries'
        fi
        (( $(date +%s) < deadline )) || { on_failure; fail 'The server did not become healthy within 45 minutes after first boot'; }
        sleep "${HEALTHY_POLL_SECONDS:-5}"
    done
}
# healthy-wait:end

# fail2ban-allowlist:begin
allowlist_runner() { # $1 LABEL: this runner's address never trips the throwaway server's fail2ban (#2092)
    step "Allowlist this runner in fail2ban ($1)"
    local probe="ci-runner-probe-$run_id"
    # A 404 only this runner requests (under /api/ so no jail counts it): the access log then names the exact
    # address the jails would ban, which can differ from the address SSH sees.
    curl -s -o /dev/null -m 20 "https://api.$domain/api/$probe" >/dev/null 2>&1 || true
    remote "bash -s" "$probe" <<'REMOTE' || fail "$1: could not allowlist this runner in fail2ban (see the lines above)"
set -euo pipefail
probe="$1"
ssh_ip="${SSH_CONNECTION%% *}"
jail_log() { grep -ho '/[^ ]*access.log' /etc/fail2ban/jail.d/automaton.conf 2>/dev/null | head -n1 || true; }
log=$(jail_log)
# The installer sets the jails up on a best-effort basis; run it again (and show why it failed) before giving up.
[ -n "$log" ] || { echo 'fail2ban jails missing; running fail2ban.sh again' >&2; bash /opt/automaton-server/fail2ban.sh --install-dir /opt/automaton-server >&2 || true; log=$(jail_log); }
[ -n "$log" ] || { echo 'no Traefik access log in /etc/fail2ban/jail.d/automaton.conf (are the Automaton jails installed?)' >&2; exit 1; }
# fail2ban.sh restarts the service; its server answers a moment later.
f2b_deadline=$(( $(date +%s) + ${FAIL2BAN_PING_SECONDS:-60} ))
until fail2ban-client ping >/dev/null 2>&1; do
    [ "$(date +%s)" -lt "$f2b_deadline" ] || { echo "fail2ban server did not answer ping within ${FAIL2BAN_PING_SECONDS:-60}s" >&2; exit 1; }
    sleep 1
done
logged_ip=$(grep -F "/$probe" "$log" 2>/dev/null | tail -n 1 | grep -o '"ClientHost":"[^"]*' | cut -d'"' -f4 || true)
ips=$(python3 -c '
import ipaddress, sys
seen = []
for tok in sys.argv[1:]:
    try: ip = str(ipaddress.ip_address(tok))
    except ValueError: continue
    if ip not in seen: seen.append(ip)
print(" ".join(seen))' "$ssh_ip" "$logged_ip")
[ -n "$ips" ] || { echo 'no runner address found (SSH and the access log gave nothing)' >&2; exit 1; }
python3 - "$ips" <<'PY'
import configparser, sys
path = '/etc/fail2ban/jail.local'
cfg = configparser.ConfigParser(allow_no_value=True, interpolation=None)
cfg.optionxform = str
cfg.read(path)
have = cfg['DEFAULT'].get('ignoreip', '').split()
for ip in sys.argv[1].split():
    if ip not in have:
        have.append(ip)
cfg['DEFAULT']['ignoreip'] = ' '.join(have)
with open(path, 'w') as f:
    cfg.write(f)
PY
fail2ban-client reload >/dev/null
# Both web jails extend the [DEFAULT] ignoreip, so the reload carries the runner into them; prove it.
for jail in automaton-scanner automaton-signin; do
    listed=$(fail2ban-client get "$jail" ignoreip 2>/dev/null || true)
    for ip in $ips; do
        grep -qwF "$ip" <<< "$listed" || { echo "jail $jail does not list $ip in ignoreip" >&2; exit 1; }
    done
done
echo "runner allowlisted in fail2ban: $ips"
REMOTE
    # A scan that started before the allowlist landed may already have banned us; lifting it is a no-op otherwise.
    for jail in automaton-scanner automaton-signin; do
        remote "fail2ban-client set $jail unbanip --all" >/dev/null 2>&1 || true
    done
    summary "- $1: this runner is in fail2ban ignoreip on the throwaway server"
}
# fail2ban-allowlist:end

wait_ssh() {
    local n
    for n in $(seq 1 60); do remote true 2>/dev/null && return 0; sleep 5; done
    fail 'SSH to the new server never answered'
}

# restore-wait:begin
wait_install_lock() { # wait until first boot's install finishes and releases /run/lock/automaton-install.lock
    local timeout="${INSTALL_LOCK_WAIT_SECONDS:-900}"
    local poll="${INSTALL_LOCK_POLL_SECONDS:-5}"
    local deadline=$(( $(date +%s) + timeout ))
    local rc=0
    while true; do
        rc=0
        remote 'flock -E 75 -n /run/lock/automaton-install.lock true' 2>/dev/null || rc=$?
        if (( rc == 0 )); then
            return 0
        fi
        if (( $(date +%s) >= deadline )); then
            on_failure
            if (( rc == 75 )); then
                fail "First-boot install did not finish and release /run/lock/automaton-install.lock within ${timeout}s" || return 1
            else
                fail "Could not check /run/lock/automaton-install.lock via SSH within ${timeout}s (last exit $rc)" || return 1
            fi
            return 1
        fi
        sleep "$poll"
    done
}

restore_failure_message() { # classify restore.sh failure from its log so the message names the real cause
    local log="$1"
    if grep -qF 'Another installation, update or restore is running.' "$log"; then
        printf '%s\n' 'Restore failed: another installation, update or restore is holding /run/lock/automaton-install.lock'
    elif grep -qiE 'age: error:|no identity matched|failed to decrypt' "$log"; then
        printf '%s\n' 'Restore failed: backup decryption failed (wrong or unreadable key)'
    elif grep -qF 'Archive or key file not found.' "$log"; then
        printf '%s\n' 'Restore failed: archive or key file not found on the rebuilt server'
    else
        printf '%s\n' 'Restore failed: restore.sh did not finish on the rebuilt server (see the restore output above)'
    fi
}
# restore-wait:end
# safety-backup:begin
listed_safety_backups() { # listed_safety_backups INSTALL_DIR: the names backup.sh --list shows that carry the safety marker
    local names name
    names=$(bash "$1/backup.sh" --install-dir "$1" --list) || return 1
    for name in $names; do
        if [[ -f "$1/backups/nightly/$name/safety" ]]; then echo "$name"; fi
    done
}
# safety-backup:end

checks() { # checks LABEL [SMOKE_LABEL]
    step "Checks ($1)"
    local smoke_label="${2:-}"
    # The certificate that Studio really serves: the Let's Encrypt run shows its issuer, the custom run the CI one.
    issuer=$(openssl s_client -connect "studio.$domain:443" -servername "studio.$domain" </dev/null 2>/dev/null | openssl x509 -noout -issuer 2>/dev/null | sed 's/^issuer= *//' || true)
    summary "- $1: certificate issuer \`${issuer:-unknown}\` ($([[ -n "$tls_args" ]] && echo custom || echo "Let's Encrypt"))"
    code() { curl -s -o /dev/null -w '%{http_code}' "$1" || true; }
    [[ "$(code "https://api.$domain/health")" == 200 ]] || fail "$1: API health is not 200"
    [[ "$(code "https://api.$domain/api/install/status")" == 200 ]] || fail "$1: API install status is not 200"
    [[ "$(code "https://studio.$domain/")" == 200 ]] || fail "$1: Studio is not 200"
    # The built-in store page is retired (#1931): store.<domain> redirects to Front Keeper or shows the install hint, and no store container runs.
    # Only a candidate run installs the new code (use_bundle); a run on a published release (a branch dispatch included) tests a release that may still ship the store.
    if $use_bundle && { [[ "$1" != "fresh install of $first" ]] || [[ "$first" == "$VERSION" ]]; }; then
        store_code=$(code "https://store.$domain/")
        [[ "$store_code" == 200 || "$store_code" == 302 ]] || fail "$1: store.$domain answers HTTP $store_code, not a redirect (302) or the install hint (200)"
        [[ -z "$(remote "docker ps -q --filter label=com.docker.compose.service=store")" ]] || fail "$1: a store container is still running"
        summary "- $1: store.$domain answers HTTP $store_code and no store container runs"
    fi

    # The fail2ban web jails read Traefik's access log: the requests above must have reached it (#2138).
    # Only a candidate run installs the new code; a published release may predate the access log.
    if $use_bundle; then
        log_bytes=$(remote 'dir=$(docker inspect -f "{{range .Mounts}}{{if eq .Destination \"/certificates\"}}{{.Source}}{{end}}{{end}}" $(docker ps -q --filter label=com.docker.compose.service=traefik | head -n1)); wc -c < "$dir/logs/access.log"' 2>/dev/null || true)
        [[ "${log_bytes//[[:space:]]/}" =~ ^[0-9]+$ && "${log_bytes//[[:space:]]/}" -gt 0 ]] || fail "$1: Traefik's access log stays empty after requests, so the web ban jails would never see an attacker"
        summary "- $1: Traefik's access log has ${log_bytes//[[:space:]]/} bytes after requests"
    fi

    first_setup=false
    # Only the release under check is known to hand the key over through setup; the previous release keeps secrets/backup-key.
    handover_step=false
    if [[ -z "${password:-}" ]]; then
        first_setup=true
        $first_from_bundle && handover_step=true
        step 'Set the administrator password from the one-time link'
        # The installer writes the link after the API turns healthy: wait for it (up to 5 minutes).
        link=''
        for _ in $(seq 1 60); do
            link=$(remote "sed -n 's#^\(https://[^ ]*\)\$#\1#p' /root/automaton-admin-link.txt 2>/dev/null | head -1" || true)
            [[ -n "$link" ]] && break
            sleep 5
        done
        [[ -n "$link" ]] || { on_failure; fail "$1: /root/automaton-admin-link.txt has no link after 5 minutes"; }
        code_param=$(python3 -I "$(dirname "${BASH_SOURCE[0]}")/link-code.py" "$link")
        [[ -n "$code_param" ]] || fail "$1: the admin link has no code"
        password="Aa1!$(openssl rand -base64 24 | tr -d '\n=')"
        status=$(jq -n --arg e "$email" --arg p "$password" --arg c "$code_param" '{email:$e,password:$p,code:$c}' |
            curl -s -o /dev/null -w '%{http_code}' -X POST "https://api.$domain/api/Account/ResetUserPassword" -H 'Content-Type: application/json' --data-binary @-)
        [[ "$status" == 204 || "$status" == 200 ]] || fail "$1: setting the administrator password returned HTTP $status"
        printf '%s' "$password" | remote 'install -m 0600 /dev/stdin /root/ci-password'
    fi

    if $handover_step; then
        wrong_backup_key() { # wrong_backup_key KEY: KEY with the last character changed, so it always differs
            local last=Q
            [[ "${1: -1}" == Q ]] && last=P
            printf '%s' "${1%?}$last"
        }
        step 'Save the backup key in setup, then the server keeps no private key'
        # The installer and the service logs must not contain the key (#2194); it comes only through the signed-in setup step.
        token=$(jq -n --arg e "$email" --arg p "$password" '{email:$e,password:$p}' |
            curl -fsS -X POST "https://api.$domain/api/Account/LoginUser" -H 'Content-Type: application/json' --data-binary @- | jq -r '.accessToken // empty')
        [[ -n "$token" ]] || fail "$1: signing in as the administrator failed"
        (umask 077; curl -fsS "https://api.$domain/api/install/backup-key" -H "Authorization: Bearer $token" | jq -r '.key // empty' > "$work/backup-key")
        [[ -s "$work/backup-key" ]] || fail "$1: setup did not hand over the backup key"
        grep -q '^AGE-SECRET-KEY-' "$work/backup-key" || fail "$1: the handed-over backup key is not an age key"
        key_secret=$(cat "$work/backup-key")
        if remote 'cat /var/log/automaton-install.log; cd /opt/automaton-server && docker compose --env-file release.env logs --no-color 2>&1' 2>/dev/null | grep -qF -- "$key_secret"; then
            fail "$1: the installer output or the service logs contain the private backup key"
        fi
        if $use_bundle; then
            repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
            (
                cd "$repo_root/src/automaton-studio-vue"
                AUTOMATON_TEST_STUDIO_URL="https://studio.$domain" AUTOMATON_TEST_ADMIN_EMAIL="$email" AUTOMATON_TEST_ADMIN_PASSWORD="$password" \
                AUTOMATON_SMOKE_DIR="${STUDIO_SMOKE_DIR:-$work/studio-smoke}/backup-key" \
                    npx playwright test --config smoke/branch-check.config.ts backup-key
            ) || fail "$1: Continue is not disabled until the backup key is confirmed saved"
        fi
        confirm_backup_key() { # confirm_backup_key KEY: the HTTP status of confirming with that pasted key, the key sent on stdin only
            jq -n --arg k "$1" '{key:$k}' | curl -s -o /dev/null -w '%{http_code}' -X POST "https://api.$domain/api/install/backup-key/confirm" \
                -H "Authorization: Bearer $token" -H 'Content-Type: application/json' --data-binary @-
        }
        wrong_status=$(confirm_backup_key "$(wrong_backup_key "$key_secret")")
        [[ "$wrong_status" == 400 ]] || fail "$1: a wrong backup key was not rejected (HTTP $wrong_status)"
        [[ "$(curl -s -o /dev/null -w '%{http_code}' "https://api.$domain/api/install/backup-key" -H "Authorization: Bearer $token")" == 200 ]] || fail "$1: the server deleted its backup key copy after a wrong key"
        [[ "$(confirm_backup_key "$key_secret")" == 204 ]] || fail "$1: confirming the backup key failed"
        [[ "$(curl -s -o /dev/null -w '%{http_code}' "https://api.$domain/api/install/backup-key" -H "Authorization: Bearer $token")" == 404 ]] || fail "$1: the backup key can still be read after confirmation"
        for _ in $(seq 1 24); do remote 'test ! -e /etc/automaton/secrets/backup-key' && break; sleep 5; done
        remote 'test ! -e /etc/automaton/secrets/backup-key && test -z "$(ls -A /var/lib/automaton/backup/key-handover)"' || fail "$1: a private backup key file is still on the server after confirmation"
        summary "- $1: setup handed over the backup key once; no private key file remains and the logs hold none"
    fi

    step 'CLI login, Runner, hello app'
    # The CLI installer is downloaded only when this server has no CLI yet. It always comes from the release under
    # check: a base install of the previous release never downloads that older release's CLI, which may have no CLI
    # files (#2097). Candidate runs already put the candidate CLI on every install with install_cli_binary.
    remote 'export PATH="$HOME/.local/bin:$PATH"; command -v automaton >/dev/null' 2>/dev/null || report_download install.sh "$VERSION"
    remote "bash -s" <<REMOTE || { on_failure; fail "$1: a CLI check failed (see the lines above)"; }
set -euo pipefail
export PATH="\$HOME/.local/bin:\$PATH"
command -v automaton >/dev/null || curl -fsSL https://github.com/rzvdaniel/automaton/releases/download/server-v$VERSION/install.sh | AUTOMATON_VERSION=server-v$VERSION sh
automaton login --server https://api.$domain --email '$email' < /root/ci-password >/dev/null
automaton whoami
for i in \$(seq 1 60); do automaton runners | grep -qw connected && break; sleep 5; done
automaton runners | grep -w main | grep -qw connected
rm -rf /root/hello && mkdir /root/hello && cd /root/hello
automaton new "CI Hello $1" --template static
automaton validate
automaton deploy --non-interactive
publish=\$(timeout 600 automaton publish --yes --slug "ci-hello-\$RANDOM") || {
    rc=\$?
    [ "\$rc" = 124 ] && echo "automaton publish did not finish within 10 minutes" >&2 || echo "automaton publish failed (exit \$rc)" >&2
    echo "--- publish output" >&2; printf '%s\n' "\$publish" | head -20 >&2
    echo "--- Traefik log lines for acme|rate" >&2
    for c in \$(docker ps -q --filter name=traefik); do docker logs --tail 400 "\$c" 2>&1 | grep -iE 'acme|rate' | tail -20 >&2 || true; done
    exit 1
}
url=\$(grep -oE 'https://[^ ]+' <<< "\$publish" | head -1)
test -n "\$url"
echo "\$url" > /root/ci-app-url
for i in \$(seq 1 60); do [ "\$(curl -s -o /dev/null -w '%{http_code}' "\$url")" = 200 ] && exit 0; sleep 5; done
echo "The published app at \$url did not answer 200" >&2; exit 1
REMOTE
    if [[ -n "$smoke_label" ]] && step_selected smoke; then
        step "Studio browser smoke check ($1)"
        local repo_root smoke_app_id smoke_out
        repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
        smoke_app_id=$(remote 'export PATH="$HOME/.local/bin:$PATH"; automaton apps --json' | jq -r '[.apps[] | select((.name // .Name) | startswith("CI Hello"))][0] | (.id // .Id) // empty' || true)
        smoke_out="${STUDIO_SMOKE_DIR:-$work/studio-smoke}/$smoke_label"
        mkdir -p "$smoke_out"
        (
            cd "$repo_root/src/automaton-studio-vue"
            AUTOMATON_TEST_STUDIO_URL="https://studio.$domain" \
            AUTOMATON_TEST_ADMIN_EMAIL="$email" \
            AUTOMATON_TEST_ADMIN_PASSWORD="$password" \
            AUTOMATON_TEST_APP_ID="$smoke_app_id" \
            AUTOMATON_TEST_APP_NAME="CI Hello" \
            AUTOMATON_SMOKE_DIR="$smoke_out" \
            STUDIO_SMOKE_BREAK_APPS="${STUDIO_SMOKE_BREAK_APPS:-}" \
                npm run smoke
        ) || fail "$1: Studio browser smoke check failed (see the lines above)"
        summary "- $1: Studio browser smoke check passed"

        step "API role-boundary and catalog checks ($1)"
        API_URL="https://api.$domain" \
        ADMIN_EMAIL="$email" \
        ADMIN_PASSWORD="$password" \
        API_CHECKS_BREAK="${API_CHECKS_BREAK:-}" \
            bash "$repo_root/scripts/ci/api-checks.sh" \
            || fail "$1: API role-boundary and catalog checks failed (see the lines above)"
        summary "- $1: API role-boundary and catalog checks passed"
    fi
    echo "Checks passed ($1)"
}

step 'Wait for first boot'
wait_ssh
# The candidate CLI goes on every first install, also the previous release's, which may have no CLI files (#2085).
install_cli_binary
if $first_from_bundle; then
    install_from_bundle
fi
wait_healthy
password=''
if [[ "$mode" == fresh ]]; then
    checks "fresh install of $first" fresh
else
    checks "fresh install of $first" ""
fi

scan() { # scan LABEL [api]: "api" adds the signed-in scan of the whole API (fresh installs only)
    step_selected scan || return 0
    depth_is_full || return 0
    allowlist_runner "$1"
    step "External scan ($1)"
    if [[ -n "$zap_pull_pid" ]]; then
        wait "$zap_pull_pid" 2>/dev/null || true
        zap_pull_pid=''
    fi
    app_url=$(remote 'cat /root/ci-app-url' 2>/dev/null || true)
    [[ -n "$app_url" ]] || app_url="https://apps.$domain/"
    local api_args=()
    local raised_limits=0
    if [[ "${2:-}" == api && -n "${API_SPEC:-}" ]]; then
        # Signed in: a developer CLI key created on this server (the password is on the server only), used as the Authorization header.
        remote "export PATH=\"\$HOME/.local/bin:\$PATH\"; rm -f /root/ci-scan-key; automaton keys create --name ci-scan-$run_id --email '$email' --out /root/ci-scan-key < /root/ci-password >/dev/null" \
            || fail "$1: could not create the CLI key for the API scan"
        remote 'cat /root/ci-scan-key' > "$work/scan-key" || fail "$1: could not read the CLI key for the API scan"
        api_args=(--api-spec "$API_SPEC" --api-key-file "$work/scan-key")
        # Raise API rate limits on this throwaway CI server during the active ZAP scan so 429 window boundaries
        # do not cause non-deterministic boolean SQLi (40018) false positives (#1916). Real servers keep default limits.
        remote 'cat > /root/ci-scan-ratelimit.yaml <<YAML
services:
  api:
    environment:
      RateLimiting__GlobalAnonymous__PermitLimit: "1000000"
      RateLimiting__RunnerApi__PermitLimit: "1000000"
      RateLimiting__GlobalAuthenticated__PermitLimit: "1000000"
      RateLimiting__AppStaticAssets__PermitLimit: "1000000"
      RateLimiting__AuthLogin__PermitLimit: "1000000"
      RateLimiting__AuthRegistration__PermitLimit: "1000000"
      RateLimiting__AuthForgotPassword__PermitLimit: "1000000"
      RateLimiting__AuthResendConfirmation__PermitLimit: "1000000"
      RateLimiting__AuthResetPassword__PermitLimit: "1000000"
      RateLimiting__AuthRefreshToken__PermitLimit: "1000000"
      RateLimiting__ApiKeyValidation__PermitLimit: "1000000"
      RateLimiting__ApiKeyFailures__PermitLimit: "1000000"
      RateLimiting__InvitationAccept__PermitLimit: "1000000"
      RateLimiting__CliApproval__PermitLimit: "1000000"
      RateLimiting__PublicAppControllerExecution__PermitLimit: "1000000"
      RateLimiting__PublicAppFlowExecution__PermitLimit: "1000000"
      RateLimiting__PublicAppStepExecution__PermitLimit: "1000000"
      RateLimiting__ActionWebhookCall__PermitLimit: "1000000"
      RateLimiting__PublicMarketplaceAppLaunch__PermitLimit: "1000000"
YAML
docker compose --project-directory /opt/automaton-server --env-file /opt/automaton-server/release.env --env-file /opt/automaton-server/.env -f /opt/automaton-server/compose.yaml -f /root/ci-scan-ratelimit.yaml up -d --no-deps api' \
            || fail "$1: could not raise API rate limits for the CI scan"
        wait_healthy
        raised_limits=1
    fi
    local scan_rc=0
    # ZAP 40018 (SQL Injection) stays warn-only until the #1916 audit is done (owner, #1911 option C).
    # ZAP 10062 (PII Disclosure) matches digit runs in generated ids and fired on a different endpoint each run (#2014); warn-only, with the matched evidence printed, until the evidence is confirmed.
    bash "$(dirname "${BASH_SOURCE[0]}")/release-scan.sh" --warn-rule 40018 --warn-rule 10062 "${api_args[@]}" "$domain" "$ip" "$app_url" || scan_rc=$?
    if [[ "$raised_limits" == 1 ]]; then
        remote 'rm -f /root/ci-scan-ratelimit.yaml && docker compose --project-directory /opt/automaton-server --env-file /opt/automaton-server/release.env --env-file /opt/automaton-server/.env -f /opt/automaton-server/compose.yaml up -d --no-deps api' || true
        wait_healthy
    fi
    [[ "$scan_rc" == 0 ]] || fail "The external scan found problems (see the summary above)"
    summary "- $1: scan passed"
}

check_email_delivery() {
    step 'Email delivery (Mailpit: invite and password reset)'
    remote "bash -s" <<REMOTE || { on_failure; fail 'Email delivery check failed (see the lines above)'; }
set -euo pipefail
api_container=\$(docker ps -q --filter label=com.docker.compose.service=api | head -1)
test -n "\$api_container"
net=\$(docker inspect --format '{{range \$k,\$v := .NetworkSettings.Networks}}{{\$k}}{{"\n"}}{{end}}' "\$api_container" | head -1)
test -n "\$net"
docker rm -f ci-mailpit >/dev/null 2>&1 || true
trap 'docker rm -f ci-mailpit >/dev/null 2>&1 || true' EXIT
docker run -d --name ci-mailpit --network "\$net" -p 127.0.0.1:8025:8025 \
    -e MP_SMTP_AUTH_ACCEPT_ANY=1 -e MP_SMTP_AUTH_ALLOW_INSECURE=1 \
    axllent/mailpit:latest >/dev/null
for i in \$(seq 1 30); do
    curl -fsS http://127.0.0.1:8025/api/v1/messages >/dev/null 2>&1 && break
    sleep 2
done
curl -fsS http://127.0.0.1:8025/api/v1/messages >/dev/null

pw=\$(cat /root/ci-password)
token=\$(python3 -c 'import json, sys; print(json.dumps({"email": sys.argv[1], "password": sys.argv[2]}))' '$email' "\$pw" |
    curl -fsS -X POST "https://api.$domain/api/Account/LoginUser" -H 'Content-Type: application/json' --data-binary @- |
    python3 -c 'import json, sys; print(json.load(sys.stdin).get("accessToken") or "")')
test -n "\$token"

smtp_status=\$(python3 -c 'import json, sys; print(json.dumps({"emailHost": sys.argv[1], "emailPort": 1025, "emailUseSsl": False, "emailAccount": sys.argv[2], "emailPassword": sys.argv[3], "fromEmail": sys.argv[4], "supportEmail": sys.argv[5]}))' \
    "ci-mailpit" "ci@$zone_name" "ci-mailpit-password" "noreply@$zone_name" "support@$zone_name" |
    curl -s -o /dev/null -w '%{http_code}' -X PUT "https://api.$domain/api/admin/installation/smtp" \
        -H "Authorization: Bearer \$token" -H 'Content-Type: application/json' --data-binary @-)
[ "\$smtp_status" = 204 ] || { echo "Saving SMTP settings returned HTTP \$smtp_status" >&2; exit 1; }

invite_email="ci-invite-$run_id@example.test"
invite_status=\$(python3 -c 'import json, sys; print(json.dumps({"email": sys.argv[1], "name": sys.argv[2]}))' "\$invite_email" "CI Invite" |
    curl -s -o /dev/null -w '%{http_code}' -X POST "https://api.$domain/api/admin/users/invite" \
        -H "Authorization: Bearer \$token" -H 'Content-Type: application/json' --data-binary @-)
[ "\$invite_status" = 200 ] || { echo "Invite user returned HTTP \$invite_status" >&2; exit 1; }

reset_status=\$(python3 -c 'import json, sys; print(json.dumps({"email": sys.argv[1]}))' '$email' |
    curl -s -o /dev/null -w '%{http_code}' -X POST "https://api.$domain/api/Account/ForgotUserPassword" \
        -H 'Content-Type: application/json' --data-binary @-)
[ "\$reset_status" = 204 ] || [ "\$reset_status" = 200 ] || { echo "ForgotUserPassword returned HTTP \$reset_status" >&2; exit 1; }

invite_ok=0; reset_ok=0
for i in \$(seq 1 30); do
    msgs=\$(curl -fsS http://127.0.0.1:8025/api/v1/messages)
    if [ "\$invite_ok" = 0 ] && python3 -c '
import json, sys
to_want = sys.argv[1].lower()
data = json.load(sys.stdin)
ok = any(
    any((t.get("Address") or "").lower() == to_want for t in (m.get("To") or []))
    and bool(m.get("Subject"))
    for m in (data.get("messages") or [])
)
sys.exit(0 if ok else 1)
' "\$invite_email" <<< "\$msgs"; then
        invite_ok=1
        echo "Invite mail arrived for \$invite_email"
    fi
    if [ "\$reset_ok" = 0 ] && python3 -c '
import json, re, sys
to_want = sys.argv[1].lower()
data = json.load(sys.stdin)
ok = any(
    any((t.get("Address") or "").lower() == to_want for t in (m.get("To") or []))
    and bool(re.search(r"reset|password", m.get("Subject") or "", re.I))
    for m in (data.get("messages") or [])
)
sys.exit(0 if ok else 1)
' '$email' <<< "\$msgs"; then
        reset_ok=1
        echo "Password reset mail arrived for $email"
    fi
    [ "\$invite_ok" = 1 ] && [ "\$reset_ok" = 1 ] && break
    sleep 2
done
[ "\$invite_ok" = 1 ] || { echo "Invite mail did not arrive in Mailpit for \$invite_email" >&2; exit 1; }
[ "\$reset_ok" = 1 ] || { echo "Password reset mail did not arrive in Mailpit for $email" >&2; exit 1; }
REMOTE
    summary "- invite mail: passed"
    summary "- reset mail: passed"
}

check_restore_check() {
    [[ "$mode" == fresh || "$mode" == all ]] || return 0
    step_selected restorecheck && with_restore || return 0
    step 'Restore check proves the first backup'
    remote "bash -s" <<'REMOTE' || { on_failure; fail 'Restore check: the first backup was not proven (see the lines above)'; }
set -euo pipefail
dir=/opt/automaton-server
[[ -n "$(bash $dir/backup.sh --install-dir $dir --list)" ]] || bash $dir/backup.sh --install-dir $dir
bash $dir/restore-check.sh --install-dir $dir
for _ in $(seq 1 60); do
    state=$(python3 -c 'import json; print(json.load(open("/etc/automaton/status/backup.json"))["restoreCheck"]["state"])' 2>/dev/null || true)
    [[ "$state" == proven ]] && exit 0
    [[ "$state" == failed ]] && break
    sleep 5
done
echo "The restore check state is '$state'" >&2; exit 1
REMOTE
    summary '- restore check: the first backup is proven in backup.json'
}
check_runner_backup() {
    step_selected restorecheck || return 0
    local started=$SECONDS
    step 'Runner backup and restore of one app through the installed Runner'
    local app_id token body
    app_id=$(remote 'export PATH="$HOME/.local/bin:$PATH"; automaton apps --json' | jq -r '[.apps[] | select((.name // .Name) | test("^CI (Neighbour|Hello)"))] | sort_by((.name // .Name) != "CI Neighbour")[0] | (.id // .Id) // empty')
    [[ -n "$app_id" ]] || fail 'Runner backup: neither CI Neighbour nor CI Hello is on this install'
    token=$(curl -fsS -X POST "https://api.$domain/api/Account/LoginUser" -H 'Content-Type: application/json' \
        -d "$(jq -n --arg e "$email" --arg p "$password" '{email:$e,password:$p}')" | jq -r '.accessToken // .AccessToken // empty')
    [[ -n "$token" ]] || fail 'Runner backup: could not sign in as the administrator'
    helper_run() { # helper_run SHELL: runs SHELL as root inside the Runner's workspace volume on the server
        remote "bash -s" <<REMOTE
set -euo pipefail
helper=\$(docker inspect --format '{{.Config.Image}}' \$(docker ps -aq --filter label=com.docker.compose.service=api | head -1))
volume=\$(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume | head -1)
test -n "\$volume"
docker run --rm --user 0:0 --entrypoint sh -v "\$volume:/v" "\$helper" -c '$1'
REMOTE
    }
    helper_run "mkdir -p /v/workspace/data/$app_id && echo runner-backup-$run_id > /v/workspace/data/$app_id/ci-backup-marker" \
        || fail 'Runner backup: could not write the app data marker'
    body=$(post_backup_run "https://api.$domain/api/admin/installation/backup-storage/run" -H "Authorization: Bearer $token") \
        || fail 'Runner backup: the backup run was refused'
    jq -e '[.runners[] | select(.apps >= 1 and (.errors | length) == 0)] | length >= 1' <<< "$body" >/dev/null \
        || fail "Runner backup: no Runner backed up an app without errors: $(jq -c '[.runners[] | {outcome, apps, errors}]' <<< "$body")"
    helper_run "rm /v/workspace/data/$app_id/ci-backup-marker" || fail 'Runner backup: could not remove the marker'
    post_backup_run "https://api.$domain/api/admin/installation/backup-storage/apps/$app_id/restore" -H "Authorization: Bearer $token" \
        -H 'Content-Type: application/json' -d '{"source":"local"}' >/dev/null || fail 'Runner backup: the restore of the app was refused or failed'
    helper_run "grep -qx runner-backup-$run_id /v/workspace/data/$app_id/ci-backup-marker" \
        || fail 'Runner backup: the restored app data does not hold the file that was backed up'
    remote 'url=$(cat /root/ci-neighbour-url 2>/dev/null) || exit 0; for i in $(seq 1 30); do [ "$(curl -s -o /dev/null -w "%{http_code}" "$url")" = 200 ] && exit 0; sleep 4; done; exit 1' \
        || fail 'Runner backup: the restored app does not open'
    summary '- Runner backup and restore: one app file was backed up and restored through the installed Runner'
    body=$(post_backup_run "https://api.$domain/api/admin/installation/backup-storage/drills/run" -H "Authorization: Bearer $token") \
        || fail 'Runner restore drill: the drill was refused'
    jq -e 'length >= 1 and all(.[]; .outcome == "succeeded" and .appsRestored >= 1)' <<< "$body" >/dev/null \
        || fail "Runner restore drill: a Runner did not prove its backup restores: $(jq -c '[.[] | {runnerName, outcome, appsRestored, error}]' <<< "$body")"
    summary "- restore drill: $(jq -r '[.[] | "\(.runnerName) restored \(.appsRestored) of \(.appsInRepository) apps"] | join(", ")' <<< "$body")"
    summary "- Runner backup step took $(format_duration $(( SECONDS - started )))"
}
storage_markers() {
    remote "bash -s" <<REMOTE
set -euo pipefail
helper=\$(docker inspect --format '{{.Config.Image}}' \$(docker ps -aq --filter label=com.docker.compose.service=api | head -1))
workspace=\$(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume | head -1)
volume=\$(docker volume ls -q --filter label=com.automaton.resource=compose-app-volume --filter label=com.automaton.app-id=$3 | head -1)
test -n "\$workspace" && test -n "\$volume"
run() { docker run --rm --user 0:0 --entrypoint sh "\$@"; }
case $1 in
    write)
        run -v "\$workspace:/v" "\$helper" -c 'mkdir -p /v/workspace/data/$2/actions/tick /v/workspace/data/$4 && echo action-state-$run_id > /v/workspace/data/$2/actions/tick/state && echo web-state-$run_id > /v/workspace/data/$4/ci-marker'
        run -v "\$volume:/v" "\$helper" -c 'echo compose-state-$run_id > /v/state' ;;
    remove)
        run -v "\$workspace:/v" "\$helper" -c 'rm /v/workspace/data/$2/actions/tick/state /v/workspace/data/$4/ci-marker'
        run -v "\$volume:/v" "\$helper" -c 'rm /v/state' ;;
    verify)
        run -v "\$workspace:/v:ro" "\$helper" -c 'grep -q action-state-$run_id /v/workspace/data/$2/actions/tick/state && grep -q web-state-$run_id /v/workspace/data/$4/ci-marker'
        run -v "\$volume:/v:ro" "\$helper" -c 'grep -q compose-state-$run_id /v/state' ;;
esac
REMOTE
}
storage_deploy_apps() {
    printf '%s' "$old_password" | remote 'umask 077; cat > /root/ci-storage-password'
    remote "bash -s" <<REMOTE
set -euo pipefail
export PATH="\$HOME/.local/bin:\$PATH"
command -v automaton >/dev/null || curl -fsSL https://github.com/rzvdaniel/automaton/releases/download/server-v$VERSION/install.sh | AUTOMATON_VERSION=server-v$VERSION sh
automaton login --server https://api.$domain --email '$email' < /root/ci-storage-password >/dev/null
rm -f /root/ci-storage-password
automaton runners install --name restored-$run_id --local --yes >/dev/null || { echo 'enrolling a Runner on the restored server failed (a product bug if the restored server refuses it)' >&2; exit 1; }
for i in \$(seq 1 60); do automaton runners | grep -w restored-$run_id | grep -qw connected && break; sleep 5; done
automaton runners | grep -w restored-$run_id | grep -qw connected
rm -rf /root/storage-web /root/storage-action /root/storage-compose /root/storage-compose.yaml
mkdir /root/storage-web && cd /root/storage-web
automaton new "CI Storage Web $run_id" --template static
automaton validate
automaton deploy --non-interactive --runner restored-$run_id
cd /root
mkdir /root/storage-action && cd /root/storage-action
automaton new "CI Storage Action $run_id" --template node
mkdir -p actions/tick
printf '%s\n' 'apiVersion: automaton.dev/v1' 'kind: Action' 'metadata:' '  name: CI Storage Tick' '  key: tick' 'spec:' '  runtime: python' '  entrypoint: main.py' '  timeoutSeconds: 60' > actions/tick/action.yaml
echo 'print("ok")' > actions/tick/main.py
automaton validate
automaton deploy --non-interactive --runner restored-$run_id
cd /root
printf '%s\n' 'services:' '  web:' '    image: nginxinc/nginx-unprivileged:alpine' '    ports:' '      - "8080"' '    volumes:' '      - data:/usr/share/nginx/html' 'volumes:' '  data:' > /root/storage-compose.yaml
automaton import-compose /root/storage-compose.yaml --out /root/storage-compose --name "CI Storage Compose $run_id"
cd /root/storage-compose
automaton create
automaton validate
automaton deploy --non-interactive --runner restored-$run_id || {
    status=\$?
    echo 'Compose deploy failed; the restored Runner log follows:' >&2
    for c in \$(docker ps -aq --filter name=automaton-self-hosted); do docker logs --tail 200 "\$c" 2>&1 | grep -viE 'password|secret|token|key' >&2 || true; done
    exit \$status
}
REMOTE
}
check_storage_restore() {
    if [[ -z "${CI_STORAGE_ENDPOINT:-}" || -z "${CI_STORAGE_BUCKET:-}" || -z "${CI_STORAGE_ACCESS_KEY:-}" || -z "${CI_STORAGE_SECRET_KEY:-}" ]]; then
        depth_is_full && fail 'Storage restore: the CI_STORAGE_* secrets are not set, so a full check cannot prove the restore from storage'
        summary '- restore from storage: not run (the CI_STORAGE_* secrets are not set)'
        return 0
    fi
    step 'Restore an Action app and a Compose app from off-site storage on the restored server'
    local token body api="https://api.$domain/api/admin/installation/backup-storage"
    token=$(jq -n --arg e "$email" --arg p "$old_password" '{email:$e,password:$p}' |
        curl -fsS -X POST "https://api.$domain/api/Account/LoginUser" -H 'Content-Type: application/json' --data-binary @- | jq -r '.accessToken // .AccessToken // empty')
    [[ -n "$token" ]] || fail 'Storage restore: could not sign in on the restored server'
    jq -n --arg e "$CI_STORAGE_ENDPOINT" --arg b "$CI_STORAGE_BUCKET" --arg a "$CI_STORAGE_ACCESS_KEY" --arg s "$CI_STORAGE_SECRET_KEY" \
        '{endpoint:$e,bucket:$b,region:"auto",accessKey:$a,secretKey:$s,keep:2}' |
        curl -fsS -X PUT "$api" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' --data-binary @- >/dev/null \
        || fail 'Storage restore: the storage settings were refused'
    storage_deploy_apps || fail 'Storage restore: could not deploy the Action app and the Compose app'
    local apps action_id compose_id web_id
    apps=$(remote 'export PATH="$HOME/.local/bin:$PATH"; automaton apps --json')
    action_id=$(jq -r --arg n "CI Storage Action $run_id" '[.apps[] | select((.name // .Name) == $n)][0] | (.id // .Id) // empty' <<< "$apps")
    compose_id=$(jq -r --arg n "CI Storage Compose $run_id" '[.apps[] | select((.name // .Name) == $n)][0] | (.id // .Id) // empty' <<< "$apps")
    web_id=$(app_id_by_name "CI Storage Web $run_id" "$apps")
    echo "Storage restore: Web app 'CI Storage Web $run_id' is $web_id"
    [[ -n "$action_id" && -n "$compose_id" && -n "$web_id" ]] || fail 'Storage restore: the deployed web, Action or Compose app is not listed'
    storage_markers write "$action_id" "$compose_id" "$web_id" || fail 'Storage restore: could not write the app data markers'
    body=$(post_backup_run "$api/run" -H "Authorization: Bearer $token") || fail 'Storage restore: the backup run was refused'
    jq -e '[.runners[] | select(.apps >= 1 and (.errors | length) == 0)] | length >= 1' <<< "$body" >/dev/null \
        || fail "Storage restore: no Runner backed up an app to storage without errors: $(jq -c '[.runners[] | {outcome, apps, errors}]' <<< "$body")"
    storage_markers remove "$action_id" "$compose_id" "$web_id" || fail 'Storage restore: could not remove the app data markers'
    local kind id name
    for kind in Action Compose Web; do
        id=$action_id; name="CI Storage Action $run_id"
        [[ $kind == Compose ]] && { id=$compose_id; name="CI Storage Compose $run_id"; }
        [[ $kind == Web ]] && { id=$web_id; name="CI Storage Web $run_id"; }
        post_app_restore "$kind" "$name" "$id" "$api/apps/$id/restore" -H "Authorization: Bearer $token" \
            || fail "Storage restore: the $kind app's restore from storage was refused or failed (a product bug if the server refuses this kind)"
    done
    storage_markers verify "$action_id" "$compose_id" "$web_id" || fail 'Storage restore: restored data is missing the web, Action or Compose marker'
    summary '- restore from storage: a Runner was enrolled on the restored server, then a web app, a deployed Action app and a deployed Compose app were backed up to off-site storage by the Runner, their data removed and each restored from storage under its own app id'
}
check_two_factor() {
    step_selected twofactor && depth_is_full || return 0
    step 'Two-factor sign-in and recovery'
    [[ -n "$password" ]] || fail 'Two-factor check: the administrator password is not known to this run'
    API_URL="https://api.$domain" ADMIN_EMAIL="$email" ADMIN_PASSWORD="$password" \
        RESET_COMMAND="ssh ${ssh_opts[*]} root@$ip bash /opt/automaton-server/reset-two-factor.sh" \
        bash "$(dirname "${BASH_SOURCE[0]}")/two-factor-check.sh" | tee "$work/two-factor.log" || fail 'Two-factor check failed (see the lines above)'
    summary "- two-factor: $(sed -n 's/^PASS: //p' "$work/two-factor.log" | paste -sd ';' | sed 's/;/; /g')"
}
check_app_networks() {
    step 'Apps on their own networks'
    remote "bash -s" <<REMOTE || { on_failure; fail 'App networks: the second app does not work (see the lines above)'; }
set -euo pipefail
export PATH="\$HOME/.local/bin:\$PATH"
rm -rf /root/hello-neighbour && mkdir /root/hello-neighbour && cd /root/hello-neighbour
automaton new "CI Neighbour" --template node
cat > server.mjs <<'JS'
import { createServer } from 'node:http';
createServer(async (request, response) => {
  if (request.url === '/api-status') {
    try { response.statusCode = (await fetch(process.env.AUTOMATON_API_URL + '/api/install/status')).status; }
    catch (error) { response.statusCode = 502; return response.end(String(error.cause ?? error)); }
  }
  response.end('Hello from CI Neighbour!');
}).listen(Number(process.env.AUTOMATON_PORT), '0.0.0.0');
JS
automaton validate
automaton deploy --non-interactive
publish=\$(timeout 600 automaton publish --yes --slug "ci-neighbour-\$RANDOM")
url=\$(grep -oE 'https://[^ ]+' <<< "\$publish" | head -1)
test -n "\$url"
echo "\$url" > /root/ci-neighbour-url
for i in \$(seq 1 60); do [ "\$(curl -s -o /dev/null -w '%{http_code}' "\$url")" = 200 ] && break; sleep 5; done
[ "\$(curl -s -o /dev/null -w '%{http_code}' "\$url")" = 200 ] || { echo "The app at \$url did not answer 200" >&2; exit 1; }
[ "\$(curl -s -o /dev/null -w '%{http_code}' "\${url%/}/api-status")" = 200 ] || { echo "The app cannot use the Automaton API: \$(curl -s "\${url%/}/api-status" | head -c 300)" >&2; exit 1; }
runner=\$(docker ps --filter name=^automaton-self-hosted- --format '{{.Names}}')
for i in \$(seq 1 20); do [ -n "\$(docker ps -q --filter label=automaton.resource=app-gateway)" ] && break; sleep 3; done
[ -n "\$(docker ps -q --filter label=automaton.resource=app-gateway)" ] || { echo "The Runner did not start the app gateway" >&2; docker logs --tail 40 "\$runner" 2>&1 | grep -i gateway >&2 || true; exit 1; }
sleep 5
docker stop "\$runner" >/dev/null
sleep 2
code=\$(curl -s -o /dev/null -w '%{http_code}' "\$url" || true)
site=\$(curl -s -o /dev/null -w '%{http_code}' "\$(cat /root/ci-app-url)" || true)
docker start "\$runner" >/dev/null
[ "\$code \$site" = '200 200' ] || { echo "The app answered \$code and the static site \$site instead of 200 while the Runner was stopped" >&2; exit 1; }
for i in \$(seq 1 30); do automaton runners | grep -w main | grep -qw connected && exit 0; sleep 3; done
echo 'The Runner did not reconnect after its restart' >&2; exit 1
REMOTE
    local apps probe neighbour logs schedule
    apps=$(remote 'export PATH="$HOME/.local/bin:$PATH"; automaton apps --json')
    probe=$(app_id_by_name 'CI Probe' "$apps"); neighbour=$(app_id_by_name 'CI Neighbour' "$apps"); logs=$(app_id_by_name 'VictoriaLogs' "$apps")
    [[ -n "$probe" && -n "$neighbour" && -n "$logs" ]] || fail "App networks: an app is missing (CI Probe '$probe', CI Neighbour '$neighbour', VictoriaLogs '$logs')"
    schedule=$(remote 'export PATH="$HOME/.local/bin:$PATH"; cd /root/hello-probe && automaton action schedule add tick --cron "*/5 * * * *" --name ci-tick' | sed -n 's/^Created schedule \([^ ]*\) .*/\1/p') || true
    [[ -n "$schedule" ]] || fail 'App networks: could not add the schedule'
    remote "bash -s -- $probe $neighbour $logs" < "$(dirname "${BASH_SOURCE[0]}")/app-network-check.sh" \
        || { on_failure; fail 'App networks: apps are not separate, or logs are missing (see the lines above)'; }
    wait_healthy
    remote "export PATH=\"\$HOME/.local/bin:\$PATH\"; cd /root/hello-probe && automaton action schedule delete $schedule --yes && for i in \$(seq 1 30); do automaton runners | grep -w main | grep -qw connected && exit 0; sleep 3; done; exit 1" >/dev/null \
        || { on_failure; fail 'App networks: could not delete the schedule, or the Runner did not reconnect'; }
    summary '- app gateway: an app and a static site stay open while the Runner is stopped'
    summary '- app networks: two apps open and use the API, neither reaches the other or the inner service of the Runner, and logs of the API, Worker and Runner arrive'
}
move_running_apps() { # move_running_apps prepare|verify: apps on the shared network before the upgrade, on their own after it (#2692)
    remote "bash -s -- $1" < "$(dirname "${BASH_SOURCE[0]}")/app-network-move.sh" || { on_failure; fail "Running apps: $1 failed (see the lines above)"; }
}
check_moved_apps() {
    step 'Running apps moved to their own networks'
    move_running_apps verify
    remote "bash -s -- $(remote 'cat /root/network-move/ids')" < "$(dirname "${BASH_SOURCE[0]}")/app-network-check.sh" \
        || { on_failure; fail 'Running apps: moved apps are not separate (see the lines above)'; }
    summary '- running apps: a web app, a static site and a Compose app moved to their own networks after the upgrade, kept their data and open; apps cannot reach each other'
}
check_schedule_and_secret() {
    step 'Schedule and secret change without manual restart'
    remote "bash -s" <<REMOTE || { on_failure; fail 'Schedule or secret check failed (see the lines above)'; }
set -euo pipefail
export PATH="\$HOME/.local/bin:\$PATH"
rm -rf /root/hello-probe && mkdir /root/hello-probe && cd /root/hello-probe
automaton new "CI Probe" --template node
python3 -c '
import json
with open("automaton.json") as f:
    d = json.load(f)
d.setdefault("application", {})["secrets"] = [{"name": "CI_SECRET", "optional": True}]
with open("automaton.json", "w") as f:
    json.dump(d, f, indent=2)
'
cat > server.mjs <<'JS'
import { createServer } from 'node:http';
createServer((request, response) => {
  response.setHeader('Content-Type', 'text/plain');
  if (request.url === '/health') return response.end('ok');
  if (request.url === '/secret') return response.end(process.env.CI_SECRET || '');
  response.end('Hello from CI Probe!');
}).listen(Number(process.env.AUTOMATON_PORT), '0.0.0.0');
JS
mkdir -p actions/tick
cat > actions/tick/action.yaml <<'YAML'
apiVersion: automaton.dev/v1
kind: Action
metadata:
  name: CI Tick
  key: tick
spec:
  runtime: python
  entrypoint: main.py
  timeoutSeconds: 60
  schedulable: true
  allowedExecutionScopes:
    - AppRunner
YAML
cat > actions/tick/main.py <<'PY'
import json
print(json.dumps({"ok": True}))
PY
automaton validate
automaton deploy --non-interactive
cron_min=\$(date -u -d '+2 minutes' +%-M)
automaton action schedule add tick --cron "\$cron_min * * * *"
printf '%s' 'secret-v1-$run_id' | automaton secrets set CI_SECRET
publish=\$(timeout 600 automaton publish --yes --slug "ci-probe-\$RANDOM")
probe_url=\$(grep -oE 'https://[^ ]+' <<< "\$publish" | head -1)
test -n "\$probe_url"

v1_ok=0
for i in \$(seq 1 30); do
    if [ "\$(curl -fsS "\$probe_url/secret" 2>/dev/null || true)" = "secret-v1-$run_id" ]; then
        v1_ok=1; break
    fi
    sleep 3
done
[ "\$v1_ok" = 1 ] || { echo "Initial secret did not reach \$probe_url/secret: HTTP \$(curl -s -o /dev/null -w '%{http_code}' "\$probe_url/secret" || true), body '\$(curl -s "\$probe_url/secret" | head -c 200 || true)', expected 'secret-v1-$run_id'" >&2; exit 1; }
echo "PASS: secret set reached the app"

printf '%s' 'secret-v2-$run_id' | automaton secrets set CI_SECRET
v2_ok=0
for i in \$(seq 1 30); do
    if [ "\$(curl -fsS "\$probe_url/secret" 2>/dev/null || true)" = "secret-v2-$run_id" ]; then
        v2_ok=1; break
    fi
    sleep 3
done
[ "\$v2_ok" = 1 ] || { echo "Changed secret did not reach \$probe_url/secret without a manual restart: HTTP \$(curl -s -o /dev/null -w '%{http_code}' "\$probe_url/secret" || true), body '\$(curl -s "\$probe_url/secret" | head -c 200 || true)', expected 'secret-v2-$run_id'" >&2; exit 1; }
echo "PASS: secret changed reached the app without a manual restart"

probe_app_id=\$(automaton apps --json | python3 -c '
import json, sys
apps = json.load(sys.stdin).get("apps") or []
for a in apps:
    if (a.get("name") or a.get("Name")) == "CI Probe":
        print(a.get("id") or a.get("Id") or "")
        break
')
test -n "\$probe_app_id"
pw=\$(cat /root/ci-password)
token=\$(python3 -c 'import json, sys; print(json.dumps({"email": sys.argv[1], "password": sys.argv[2]}))' '$email' "\$pw" |
    curl -fsS -X POST "https://api.$domain/api/Account/LoginUser" -H 'Content-Type: application/json' --data-binary @- |
    python3 -c 'import json, sys; print(json.load(sys.stdin).get("accessToken") or "")')
test -n "\$token"

sched_ok=0
for i in \$(seq 1 60); do
    execs=\$(curl -fsS -H "Authorization: Bearer \$token" "https://api.$domain/api/apps/\$probe_app_id/action-executions" 2>/dev/null || echo '[]')
    if python3 -c '
import json, sys
execs = json.load(sys.stdin)
if not isinstance(execs, list):
    sys.exit(1)
ok = any(
    (e.get("moduleKey") or e.get("ModuleKey") or e.get("actionKey") or e.get("ActionKey")) == "tick"
    and (e.get("status") or e.get("Status")) == "Succeeded"
    for e in execs if isinstance(e, dict)
)
sys.exit(0 if ok else 1)
' <<< "\$execs" 2>/dev/null; then
        sched_ok=1; break
    fi
    sleep 3
done
[ "\$sched_ok" = 1 ] || { echo "Scheduled action 'tick' did not record a Succeeded execution within 180s (app \$probe_app_id; last executions response: \$(printf '%s' "\$execs" | head -c 1500))" >&2; exit 1; }
echo "PASS: schedule ran (action 'tick' recorded a Succeeded execution)"
REMOTE
    summary "- secret changed: passed"
    summary "- schedule ran: passed"
}

# update-probe:begin (sourced by scripts/tests/release-install-check-test.sh)
probe_pid=''
probe_file=''
probe_died=false
private_app_url=''
probe_rows=()
probe_tool="$(dirname "${BASH_SOURCE[0]}")/availability-probe.py"
probe_start() { # probe_start PHASE: asks the public app, the private app, Studio, the API and the store every second from this machine until probe_stop
    probe_file="$work/probe-${1// /-}.log"
    local app_url
    app_url=$(remote 'cat /root/ci-app-url 2>/dev/null' || true)
    local targets=("studio=https://studio.$domain/" "api=https://api.$domain/health" "store=https://store.$domain/")
    [[ -z "$app_url" ]] || targets+=("public-app=$app_url")
    local cookies=()
    [[ -z "$private_app_url" ]] || { targets+=("private-app=$private_app_url"); cookies=(--cookie "private-app=$work/private-app-cookie"); }
    python3 "$probe_tool" probe --out "$probe_file" "${cookies[@]}" "${targets[@]}" &
    probe_pid=$!
    probe_phase="$1"
}
probe_stop() {
    [[ -n "$probe_pid" ]] || return 0
    probe_died=false
    kill -TERM "$probe_pid" 2>/dev/null || probe_died=true
    wait "$probe_pid" 2>/dev/null || true
    probe_pid=''
    local name longest failed refused
    while IFS=$'\t' read -r name longest failed refused; do
        probe_rows+=("| $probe_phase | $name | $longest s | $failed | $refused |")
    done < <(python3 "$probe_tool" summary "$probe_file" 2>/dev/null || true)
}
probe_report() {
    (( ${#probe_rows[@]} > 0 )) || return 0
    summary ""
    summary "#### Time away during the update (a failed request during a side-by-side server update fails the check, except for the public app)"
    summary "| Phase | Address | Longest time without a good answer | Failed requests | Refused by the rate limit |"
    summary "| --- | --- | --- | --- | --- |"
    local row
    for row in "${probe_rows[@]}"; do summary "$row"; done
    printf '%s\n' "${probe_rows[@]}"
}
require_no_failed_requests() { # after probe_stop: the API, the store, Studio and the private app answered during the whole update (#2789)
    local log reason found
    log=$(remote 'cat /root/update.log /var/lib/automaton/update/work/run.log 2>/dev/null' || true)
    if ! grep -qF 'Starting the new API next to the running one.' <<< "$log"; then
        reason=$(sed -nE 's/^Replacing the API; it is away for a moment \((.*)\)\.\r?$/\1/p' <<< "$log" | head -n1)
        case "$reason" in
            'the release can only run next to '*|'the release does not name a version it can run next to'|*' changes too')
                summary "- server update: the API was replaced, not updated side by side ($reason), so failed requests are only reported"
                return 0 ;;
        esac
        probe_report
        fail "The server update did not run side by side: ${reason:-the update log does not say why}"
        return 1
    fi
    ! $probe_died || { fail 'The probe stopped before the server update ended, so nothing is proven'; return 1; }
    if ! found=$(python3 "$probe_tool" check "$probe_file" api store studio private-app); then
        probe_report
        fail "The server update was noticed: $(paste -sd';' <<< "$found")"
        return 1
    fi
    summary '- server update side by side: the API, the store, Studio and a private app answered every request'
}
# update-probe:end
deploy_private_app() { # an app only its owner can open, and the owner's cookie for the probe
    step 'Deploy a private app to ask during the update'
    remote "bash -s" <<'REMOTE' || { on_failure; fail 'Private app: deploy failed (see the lines above)'; }
set -euo pipefail
export PATH="$HOME/.local/bin:$PATH"
rm -rf /root/private-app && mkdir /root/private-app && cd /root/private-app
automaton new 'CI Private' --template static
automaton deploy --non-interactive
REMOTE
    local id token code='' anonymous attempt
    id=$(remote 'export PATH="$HOME/.local/bin:$PATH"; automaton apps --json' | jq -r '[.apps[] | select((.name // .Name) == "CI Private")][0] | (.id // .Id) // empty')
    [[ -n "$id" ]] || fail 'Private app: it is not in the list of apps'
    token=$(jq -n --arg e "$email" --arg p "$password" '{email:$e,password:$p}' |
        curl -fsS -X POST "https://api.$domain/api/Account/LoginUser" -H 'Content-Type: application/json' --data-binary @- | jq -r '.accessToken // empty')
    [[ -n "$token" ]] || fail 'Private app: signing in as the administrator failed'
    (umask 077; curl -fsS -X POST "https://api.$domain/api/apps/$id/runtime-launch" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
        -d '{}' -D "$work/private-app-headers" -o "$work/private-app-launch" || exit 1
        sed -nE 's/^set-cookie: *(automaton_runtime_[^;]+);.*/\1/Ip' "$work/private-app-headers" | tr -d '\r' | head -n1 > "$work/private-app-cookie") \
        || fail 'Private app: Studio could not open it'
    private_app_url=$(jq -r '.runtimeUrl // empty' "$work/private-app-launch")
    [[ -n "$private_app_url" && -s "$work/private-app-cookie" ]] || fail 'Private app: no address or cookie came back'
    for attempt in $(seq 1 24); do
        code=$(curl -s -m 10 -o "$work/private-app-body" -w '%{http_code}' -H @- "$private_app_url" <<< "Cookie: $(cat "$work/private-app-cookie")" || true)
        [[ "$code" == 200 ]] && break
        if [[ "$attempt $code" == '10 404' ]] && dpkg --compare-versions "$first" le 0.2.288; then # there a deploy can lose the app's route; the next one brings it back (#2814)
            summary '- private app: it had no address after its deploy (#2814), so it was deployed again'
            remote 'export PATH="$HOME/.local/bin:$PATH"; cd /root/private-app && automaton deploy --non-interactive' || fail 'Private app: the second deploy failed'
        fi
        sleep 5
    done
    [[ "$code" == 200 ]] || fail "Private app: it answers $code to its owner: $(head -c 200 "$work/private-app-body" 2>/dev/null | tr '\n' ' ')"
    anonymous=$(curl -s -m 10 -o /dev/null -w '%{http_code}' "$private_app_url" || true)
    [[ "$anonymous" == 401 ]] || fail "Private app: it answers $anonymous without a sign-in instead of 401"
}

if [[ "$mode" == upgrade || "$mode" == all ]]; then
    step "Write app data marker before upgrade"
    upgrade_app_id=$(remote 'export PATH="$HOME/.local/bin:$PATH"; automaton apps --json' | jq -r '[.apps[] | select((.name // .Name) | startswith("CI Hello"))][0] | (.id // .Id) // empty')
    [[ -n "$upgrade_app_id" ]] || fail 'Upgrade data check: the CI Hello app is not on the first install'
    first_app_url=$(remote 'cat /root/ci-app-url')
    [[ -n "$first_app_url" ]] || fail 'Runner upgrade check: /root/ci-app-url is empty on the first install'
    remote "bash -s" <<REMOTE || { on_failure; fail 'Upgrade data check: could not write the app marker before upgrade'; }
set -euo pipefail
helper=\$(docker inspect --format '{{.Config.Image}}' \$(docker ps -aq --filter label=com.docker.compose.service=api | head -1))
volume=\$(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume | head -1)
test -n "\$volume"
docker run --rm --user 0:0 --entrypoint sh -v "\$volume:/v" "\$helper" -c 'mkdir -p /v/workspace/data/$upgrade_app_id && echo upgrade-marker-$run_id > /v/workspace/data/$upgrade_app_id/ci-upgrade-marker'
REMOTE

    if $use_bundle; then
        step 'Put running apps on the shared network before the upgrade'
        move_running_apps prepare
    fi

    step 'Save backup settings before the upgrade'
    remote "printf 'keep=14\\ntime=01:00\\n' > /etc/automaton/backup-settings" || fail 'Backup settings check: could not save the settings'

    deploy_private_app

    step "Upgrade $first to $VERSION"
    wait_install_lock
    # Releases up to 0.2.288 update side by side only with this setting; later ones do it by default.
    if dpkg --compare-versions "$VERSION" le 0.2.288; then remote "echo API_SIDE_BY_SIDE=true >> /opt/automaton-server/.env"; fi
    probe_start "server update"
    traefik_state='c=$(docker ps -q --filter label=com.docker.compose.service=traefik | head -n1); printf "%s %s %s" "$(docker inspect -f "{{.State.StartedAt}}" "$c")" "$(sha256sum /etc/automaton/traefik.yml 2>/dev/null | cut -d" " -f1)" "$(docker inspect -f "{{.Image}}" "$c")"'
    traefik_before=$(remote "$traefik_state" 2>/dev/null || true)
    if $use_bundle; then
        scp "${ssh_opts[@]}" "$BUNDLE_ARCHIVE" "root@$ip:/root/automaton-server.tar.gz" >/dev/null
        scp "${ssh_opts[@]}" "$BUNDLE_CHECKSUM" "root@$ip:/root/automaton-server.tar.gz.sha256" >/dev/null
        remote "bash -s" <<REMOTE || { on_failure; fail "Upgrade to $VERSION failed"; }
set -euo pipefail
cd /root
sha256sum -c automaton-server.tar.gz.sha256
bash /opt/automaton-server/update.sh --version server-v$VERSION --bundle /root/automaton-server.tar.gz --checksum /root/automaton-server.tar.gz.sha256 2>&1 | tee /root/update.log
if grep "the old API is still busy" /root/update.log; then exit 1; fi
REMOTE
        install_cli_binary
    else
        remote "bash -s" <<REMOTE || { on_failure; fail "Upgrade to $VERSION failed"; }
set -euo pipefail
export PATH="\$HOME/.local/bin:\$PATH"
automaton server update --version $VERSION --wait --timeout 1800
REMOTE
    fi
    wait_healthy
    traefik_after=$(remote "$traefik_state" 2>/dev/null || true)
    # Compose recreates Traefik by itself when its image changes, so only an unchanged config hash and image count.
    read -r tb_start tb_yml tb_image <<<"$traefik_before"
    read -r ta_start ta_yml ta_image <<<"$traefik_after"
    if [[ -n "$tb_start" && "$tb_yml" == "$ta_yml" && "$tb_image" == "$ta_image" && "$tb_start" != "$ta_start" ]]; then
        fail "Upgrade to $VERSION restarted Traefik although traefik.yml did not change (#2156)"
    fi
    summary "- Upgrade to $VERSION: Traefik start time checked against its config (#2156)"
    probe_stop
    require_no_failed_requests

    step 'Verify backup settings survived the upgrade'

    remote "bash -s" <<'REMOTE' || { on_failure; fail 'Backup settings check: the upgrade reset the number of backups or the nightly time'; }
set -euo pipefail
grep -qx 'keep=14' /etc/automaton/backup-settings
grep -qx 'time=01:00' /etc/automaton/backup-settings
grep -q 'OnCalendar=\*-\*-\* 01:00:00' /etc/systemd/system/automaton-backup.timer
! grep -q -- '--keep' /etc/systemd/system/automaton-backup.service
systemctl is-enabled --quiet automaton-backup-settings.path
REMOTE
    summary "- backup settings survive upgrade: passed"

    step "Verify app data survived upgrade"
    if [[ "${UPGRADE_REMOVE_MARKER:-}" == 1 ]]; then
        echo 'UPGRADE_REMOVE_MARKER=1: removing the upgrade marker before reading it back.'
        remote "bash -s" <<REMOTE
set -euo pipefail
helper=\$(docker inspect --format '{{.Config.Image}}' \$(docker ps -aq --filter label=com.docker.compose.service=api | head -1))
volume=\$(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume | head -1)
docker run --rm --user 0:0 --entrypoint sh -v "\$volume:/v" "\$helper" -c 'rm -f /v/workspace/data/$upgrade_app_id/ci-upgrade-marker'
REMOTE
    fi
    remote "bash -s" <<REMOTE || { on_failure; fail 'Upgrade data check: app marker did not survive the upgrade'; }
set -euo pipefail
helper=\$(docker inspect --format '{{.Config.Image}}' \$(docker ps -aq --filter label=com.docker.compose.service=api | head -1))
volume=\$(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume | head -1)
test -n "\$volume"
docker run --rm --entrypoint cat -v "\$volume:/v:ro" "\$helper" /v/workspace/data/$upgrade_app_id/ci-upgrade-marker | grep -q "upgrade-marker-$run_id"
REMOTE
    summary "- data survives upgrade: passed"

    step "Upgrade Runner and verify hello app still answers 200"
    probe_start "Runner upgrade"
    remote "bash -s" <<REMOTE || { on_failure; fail 'Runner upgrade check failed (see the lines above)'; }
set -euo pipefail
export PATH="\$HOME/.local/bin:\$PATH"
for attempt in \$(seq 1 20); do
    out=\$(automaton runners upgrade main --wait --timeout 600 2>&1) && { printf '%s\\n' "\$out"; break; }
    printf '%s\\n' "\$out" >&2
    case "\$out" in *'running a deploy or an Action'*) [ "\$attempt" -lt 20 ] && { sleep 15; continue; } ;; esac
    exit 1
done
for i in \$(seq 1 30); do
    [ "\$(curl -s -o /dev/null -w '%{http_code}' '$first_app_url')" = 200 ] && exit 0
    sleep 5
done
echo "The hello app at $first_app_url did not answer 200 after Runner upgrade" >&2; exit 1
REMOTE
    probe_stop
    summary "- Runner upgrade: passed"
    step "The public app sends the security headers"
    for attempt in $(seq 1 24); do
        curl -s -m 10 -o /dev/null -D "$work/app-headers" "$first_app_url" || true
        missing=''
        for header in strict-transport-security x-content-type-options content-security-policy; do
            grep -qi "^$header:" "$work/app-headers" || missing+=" $header"
        done
        [[ -n "$missing" ]] || break
        sleep 5
    done
    [[ -z "$missing" ]] || fail "The public app answers without:$missing"
    step "Deploy the public app again and measure how long it is away"
    probe_start "app deploy"
    remote 'export PATH="$HOME/.local/bin:$PATH"; cd /root/hello && automaton deploy --non-interactive' || { probe_stop; fail 'Redeploy of the hello app failed'; }
    probe_stop
    probe_report
    private_app_url=''
    remote 'export PATH="$HOME/.local/bin:$PATH"; cd /root/private-app && automaton delete --yes </dev/null && rm -rf /root/private-app' || fail 'Private app: it could not be deleted'
    if $use_bundle; then check_moved_apps; fi

    remote 'rm -rf /root/hello'
    checks "after the upgrade to $VERSION" upgrade
fi
if [[ "$mode" == restore || "$mode" == all ]]; then
    [[ "$mode" == all ]] && scan "upgrade"
    if with_restore; then
    step 'Take a backup on the first install'
    app_id=$(remote 'export PATH="$HOME/.local/bin:$PATH"; automaton apps --json' | jq -r '[.apps[] | select((.name // .Name) | startswith("CI Hello"))][0] | (.id // .Id) // empty')
    [[ -n "$app_id" ]] || fail 'Restore check: the CI Hello app is not on the first install'
    compare_tool="$(dirname "${BASH_SOURCE[0]}")/restore-compare.sh"
    remote "bash -s" <<REMOTE || { on_failure; fail 'Restore check: the first install could not take a backup'; }
set -euo pipefail
bash /opt/automaton-server/backup.sh
ls -1t /opt/automaton-server/backups/nightly/*.tar.age | head -1 > /root/ci-archive
test -s /root/ci-archive
REMOTE
    scp "${ssh_opts[@]}" "$compare_tool" "root@$ip:/root/restore-compare.sh" >/dev/null
    remote "bash -s" > "$work/expected" <<'REMOTE' || fail 'Restore check: could not read what the backup holds'
set -euo pipefail
dir=$(ls -1dt /opt/automaton-server/backups/nightly/automaton-*/ | head -1)
docker compose --project-directory /opt/automaton-server --env-file /opt/automaton-server/release.env --env-file /opt/automaton-server/.env -f /opt/automaton-server/compose.yaml exec -T postgres pg_restore --data-only -f - < "$dir/database.dump" | bash /root/restore-compare.sh tables-expected
REMOTE
    [[ $(grep -c '^table' "$work/expected") -ge 1 ]] || fail 'Restore check: the backup holds no database tables'
    archive_path=$(remote 'cat /root/ci-archive')
    # The backup key never goes into the log: a file in the private work directory, then a root-only file on the rebuilt server.
    # A candidate install handed the key over in setup (already in $work); an older release still keeps it on the server.
    [[ -s "$work/backup-key" ]] || remote 'cat /etc/automaton/secrets/backup-key' > "$work/backup-key" || fail 'Restore check: the first install has no backup key to restore with'
    [[ -s "$work/backup-key" ]] || fail 'Restore check: the backup key is empty'
    scp "${ssh_opts[@]}" "root@$ip:$archive_path" "$work/backup.tar.age" >/dev/null
    old_password="$password"
    fi

    step "Rebuild the same server (fresh install of $VERSION)"
    tag="server-v$VERSION"
    if [[ -z "$tls_args" ]]; then
        # Let's Encrypt fallback: new names for the new install (the CI certificate covers only the fixed ones).
        domain="r${RUN_ID:-local}-$$.$zone_name"; domain="${domain,,}"
        extra_domains+=("$domain")
    fi
    if $use_bundle; then
        make_user_data_ssh "$work/user-data-b"
        hcloud server rebuild "$server_id" --image ubuntu-24.04 --user-data-from-file "$work/user-data-b" >/dev/null \
            || fail 'hcloud server rebuild failed'
        [[ -n "$tls_args" ]] || point_dns
        wait_ssh
        install_from_bundle
    else
        make_user_data "$tag" "$domain" "$work/user-data-b"
        hcloud server rebuild "$server_id" --image ubuntu-24.04 --user-data-from-file "$work/user-data-b" >/dev/null \
            || fail 'hcloud server rebuild failed'
        report_download install-automaton.sh "$VERSION"
        [[ -n "$tls_args" ]] || point_dns
        wait_ssh
    fi
    install_cli_binary
    wait_healthy
    step 'Wait for first-boot install to finish'
    wait_install_lock
    if [[ "$mode" == all ]]; then
        password=''
        checks "fresh install of $VERSION" fresh
        scan "fresh install" api
        check_email_delivery
        check_schedule_and_secret
        check_restore_check
        check_runner_backup
        check_two_factor
        if depth_is_full; then
        allowlist_runner destructive   # the scans may be skipped (--only), the ban check needs the runner exempt
        step 'Destructive checks (Docker restart, full disk, SSH and firewall, ban)'
        DOMAIN="$domain" EMAIL="$email" PASSWORD="$password" SERVER_IP="$ip" SSH_KEY="$work/key" \
            bash "$(dirname "${BASH_SOURCE[0]}")/destructive-checks.sh" || fail 'A destructive check failed (see the lines above)'
        fi
    fi

    if ! with_restore; then
        echo "All checks passed ($mode)"
        exit 0
    fi

    step 'Restore the backup with the key'
    scp "${ssh_opts[@]}" "$work/backup.tar.age" "root@$ip:/root/backup.tar.age" >/dev/null
    if [[ "${RESTORE_WRONG_KEY:-}" == 1 ]]; then
        echo 'RESTORE_WRONG_KEY=1: restoring with a freshly generated key that did not encrypt the backup.'
        remote 'image=$(grep -m1 "^AGE_IMAGE=" /opt/automaton-server/release.env | cut -d= -f2-); docker run --rm "$image" age-keygen 2>/dev/null | grep -v "^#" > /root/backup-key; chmod 600 /root/backup-key'
    else
        remote 'install -m 0600 /dev/stdin /root/backup-key' < "$work/backup-key"
    fi
    remote 'c="docker compose --project-directory /opt/automaton-server --env-file /opt/automaton-server/release.env --env-file /opt/automaton-server/.env -f /opt/automaton-server/compose.yaml"; $c stop worker && $c stop api' >/dev/null \
        || fail 'Restore: could not stop the Worker and the API before restoring'
    if ! remote "bash /opt/automaton-server/restore.sh --archive /root/backup.tar.age --key /root/backup-key --confirm $domain" > "$work/restore.log" 2>&1; then
        echo '--- restore output (it holds no secrets)'; tail -n 25 "$work/restore.log" | grep -viE 'token|secret|password|AGE-SECRET' || true
        fail "$(restore_failure_message "$work/restore.log")"
    fi
    wait_healthy

    step 'Checks on the restored server'
    safety_backups=$(remote "$(declare -f listed_safety_backups); listed_safety_backups /opt/automaton-server") || fail 'Restored server: could not list the backups'
    [[ -n "$safety_backups" ]] || fail 'Restored server: backup.sh --list shows no safety backup (with its safety marker) after the restore'
    summary "- restore: safety backup listed with its marker ($(echo $safety_backups))"
    code() { curl -s -o /dev/null -w '%{http_code}' "$1" || true; }
    [[ "$(code "https://studio.$domain/")" == 200 ]] || fail 'Restored server: Studio is not 200'
    remote 'export PATH="$HOME/.local/bin:$PATH"; command -v automaton >/dev/null' 2>/dev/null || report_download install.sh "$VERSION"
    remote "bash -s" <<REMOTE || { on_failure; fail 'Restored server: user or app is missing (see the lines above)'; }
set -euo pipefail
export PATH="\$HOME/.local/bin:\$PATH"
command -v automaton >/dev/null || curl -fsSL https://github.com/rzvdaniel/automaton/releases/download/server-v$VERSION/install.sh | AUTOMATON_VERSION=server-v$VERSION sh
# The password of the first install: signing in with it proves the user came from the backup.
printf '%s' '$old_password' | automaton login --server https://api.$domain --email '$email' >/dev/null
automaton whoami
automaton apps --json | grep -q '$app_id'
volume=\$(docker volume ls -q --filter label=automaton.resource=machine-workspace-volume | head -1)
REMOTE
    remote 'docker compose --project-directory /opt/automaton-server --env-file /opt/automaton-server/release.env --env-file /opt/automaton-server/.env -f /opt/automaton-server/compose.yaml exec -T postgres psql -U automaton -d automaton -At -f -' \
        < <(bash "$compare_tool" counts-sql) | bash "$compare_tool" tables-actual > "$work/actual" || fail 'Restore compare: could not count the restored rows'
    compared=$(bash "$compare_tool" compare "$work/expected" "$work/actual") || { echo "$compared"; fail 'Restore compare: the restored server does not match the backup (see the lines above)'; }
    echo "$compared"
    summary "- restore: passed (user and database tables came back after the rebuild; $compared)"
    check_storage_restore
    echo "All checks passed ($mode)"
    exit 0
fi
if [[ "$mode" == fullscan ]]; then
    step 'Signed-in full scan'
    [[ -n "${API_SPEC:-}" || -n "${SCAN_SHORT:-}" ]] || fail 'fullscan needs API_SPEC (the release openapi.json)'
    allowlist_runner fullscan
    . "$(dirname "${BASH_SOURCE[0]}")/scan-canary.sh"
    canary_start_script | remote 'bash -s' || fail 'Full scan: could not start the canary'
    remote "export PATH=\"\$HOME/.local/bin:\$PATH\"; rm -f /root/ci-scan-key; automaton keys create --name ci-full-scan-$run_id --email '$email' --out /root/ci-scan-key < /root/ci-password >/dev/null" \
        || fail 'Full scan: could not create the CLI key'
    remote 'cat /root/ci-scan-key' > "$work/scan-key" || fail 'Full scan: could not read the CLI key'
    remote 'cat /root/ci-password' > "$work/admin-password" || fail 'Full scan: could not read the administrator password'
    FAILING_JSON="${FAILING_JSON:-}" bash "$(dirname "${BASH_SOURCE[0]}")/release-full-scan.sh" ${SCAN_SHORT:+--short} --api-spec "${API_SPEC:-}" \
        --api-key-file "$work/scan-key" --password-file "$work/admin-password" "$domain" "$email" || fail 'The full scan found problems (see the summary above)'
    summary '- full scan: passed'
    exit 0
fi
scan "$mode" "$([[ "$mode" == fresh ]] && echo api)"
if [[ "$mode" == fresh ]] || { [[ "$mode" == upgrade ]] && depth_is_full; }; then
    check_email_delivery
    check_schedule_and_secret
    [[ "$mode" == fresh ]] && $use_bundle && check_app_networks
    check_restore_check
    [[ "$mode" == fresh ]] && check_runner_backup
fi
summary "- $mode: passed"
echo "All checks passed ($mode)"
