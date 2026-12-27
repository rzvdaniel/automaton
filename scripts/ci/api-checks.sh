#!/usr/bin/env bash
# Proves API role boundaries (stranger, regular user, plain Admin, SysAdmin) across the six endpoint groups
# (admin, users, apps, runners, installation, api-keys; one read and one write each) and verifies the catalog
# app lifecycle (install -> running -> delete).
#
# Environment:
#   API_URL          Base URL of the Automaton API (e.g. https://api.ci.automatontest.fyi)
#   ADMIN_EMAIL      SysAdmin email address
#   ADMIN_PASSWORD   SysAdmin password (never printed)
#   API_CHECKS_BREAK Optional: "<group>:<op>:<role>=<status>" to override one expected status for negative testing.
#
# Prints one PASS/FAIL line per check and exits non-zero if any check fails.
set -euo pipefail

API_URL="${API_URL:?API_URL is required}"
API_URL="${API_URL%/}"
ADMIN_EMAIL="${ADMIN_EMAIL:?ADMIN_EMAIL is required}"
ADMIN_PASSWORD="${ADMIN_PASSWORD:?ADMIN_PASSWORD is required}"

work=$(mktemp -d)
pass_count=0
fail_count=0
created_user_ids=()
created_catalog_app_id=''
sysadmin_token=''

# Make an HTTP request without ever printing tokens or passwords.
# Usage: api_call TOKEN METHOD PATH [JSON_BODY]
# Writes response body to $work/resp and prints HTTP status code.
api_call() {
    local token="$1" method="$2" path="$3" body="${4:-}"
    local args=(-sS -o "$work/resp" -w '%{http_code}' -X "$method")
    if [[ -n "$token" ]]; then
        args+=(-H "Authorization: Bearer $token")
    fi
    if [[ -n "$body" ]]; then
        args+=(-H 'Content-Type: application/json' --data "$body")
    fi
    curl "${args[@]}" "$API_URL$path" || echo "000"
}

login() {
    local email="$1" password="$2"
    local payload status token try
    payload=$(jq -n --arg e "$email" --arg p "$password" '{email:$e,password:$p}')
    # The API allows five sign-ins a minute, and the steps before this one use some of them.
    for try in 1 2 3 4; do
        status=$(api_call '' POST '/api/Account/LoginUser' "$payload")
        [[ "$status" == 429 && "$try" != 4 ]] || break
        echo "sign-in limit reached, waiting ${LOGIN_WAIT_SECONDS:-25}s (attempt $try)" >&2
        sleep "${LOGIN_WAIT_SECONDS:-25}"
    done
    if [[ "$status" != 200 ]]; then
        echo "FAIL setup login ($email): expected 200, got $status" >&2
        return 1
    fi
    token=$(jq -r '.accessToken // .AccessToken // empty' "$work/resp")
    if [[ -z "$token" ]]; then
        echo "FAIL setup login ($email): no accessToken in response" >&2
        return 1
    fi
    printf '%s' "$token"
}

cleanup() {
    set +e
    if [[ -n "$sysadmin_token" ]]; then
        if [[ -n "$created_catalog_app_id" ]]; then
            api_call "$sysadmin_token" DELETE "/api/apps/$created_catalog_app_id" >/dev/null 2>&1 || true
        fi
        local entry uid uemail
        for entry in "${created_user_ids[@]}"; do
            uid="${entry%%:*}"
            uemail="${entry#*:}"
            api_call "$sysadmin_token" DELETE "/api/admin/users/$uid/hard" \
                "$(jq -n --arg c "$uemail" '{confirmationText:$c}')" >/dev/null 2>&1 || true
        done
    fi
    rm -rf "$work"
}
trap cleanup EXIT

record_check() {
    local group="$1" op="$2" role="$3" method="$4" path="$5" expected="$6" actual="$7"
    local key="${group}:${op}:${role}"
    if [[ -n "${API_CHECKS_BREAK:-}" && "${API_CHECKS_BREAK%%=*}" == "$key" ]]; then
        expected="${API_CHECKS_BREAK#*=}"
    fi
    if [[ "$actual" == "$expected" ]]; then
        printf 'PASS %-13s %-5s %-8s %s %s -> %s\n' "$group" "$op" "$role" "$method" "$path" "$actual"
        pass_count=$((pass_count + 1))
    else
        printf 'FAIL %-13s %-5s %-8s %s %s -> got %s, expected %s\n' "$group" "$op" "$role" "$method" "$path" "$actual" "$expected"
        fail_count=$((fail_count + 1))
    fi
}

# 1. Sign in as SysAdmin and create a regular user and a plain Admin.
sysadmin_token=$(login "$ADMIN_EMAIL" "$ADMIN_PASSWORD")

rand_id="$(date +%s)-$RANDOM"
user_email="ci-user-${rand_id}@example.invalid"
user_pass="Aa1!$(openssl rand -base64 18 | tr -d '\n=')"
admin_email="ci-admin-${rand_id}@example.invalid"
admin_pass="Aa1!$(openssl rand -base64 18 | tr -d '\n=')"

create_user_status=$(api_call "$sysadmin_token" POST '/api/admin/users' \
    "$(jq -n --arg e "$user_email" --arg p "$user_pass" '{email:$e,name:"CI Regular User",password:$p,administrator:false,mustChangePassword:false}')")
if [[ "$create_user_status" != 200 ]]; then
    echo "FAIL setup create regular user: expected 200, got $create_user_status" >&2
    exit 1
fi
user_id=$(jq -r '.userId // .UserId // empty' "$work/resp")
[[ -n "$user_id" ]] && created_user_ids+=("$user_id:$user_email")

create_admin_status=$(api_call "$sysadmin_token" POST '/api/admin/users' \
    "$(jq -n --arg e "$admin_email" --arg p "$admin_pass" '{email:$e,name:"CI Plain Admin",password:$p,administrator:true,mustChangePassword:false}')")
if [[ "$create_admin_status" != 200 ]]; then
    echo "FAIL setup create plain Admin: expected 200, got $create_admin_status" >&2
    exit 1
fi
admin_id=$(jq -r '.userId // .UserId // empty' "$work/resp")
[[ -n "$admin_id" ]] && created_user_ids+=("$admin_id:$admin_email")

user_token=$(login "$user_email" "$user_pass")
admin_token=$(login "$admin_email" "$admin_pass")

declare -A TOKENS=(
    [stranger]=""
    [user]="$user_token"
    [admin]="$admin_token"
    [sysadmin]="$sysadmin_token"
)
ROLES=(stranger user admin sysadmin)

# Fetch current store settings and main runner so write checks are safe no-ops.
if [[ "$(api_call "$sysadmin_token" GET '/api/admin/settings/store')" != 200 ]]; then
    echo "FAIL setup read store settings" >&2
    exit 1
fi
store_settings_json=$(cat "$work/resp")

if [[ "$(api_call "$sysadmin_token" GET '/api/runners')" != 200 ]]; then
    echo "FAIL setup list runners" >&2
    exit 1
fi
main_runner_json=$(jq -c '[.[] | select((.name // .Name) == "main")][0] // .[0] // empty' "$work/resp")
main_runner_id=$(jq -r '.id // .Id // empty' <<< "$main_runner_json")
if [[ -z "$main_runner_id" ]]; then
    echo "FAIL setup find main runner" >&2
    exit 1
fi
runner_update_json=$(jq -c '{
    name: (.name // .Name),
    version: (.version // .Version),
    machineName: (.machineName // .MachineName),
    ipAddress: (.ipAddress // .IpAddress),
    capabilities: (.capabilities // .Capabilities)
}' <<< "$main_runner_json")

# Expected status table: "<group>:<op>:<role>" -> expected HTTP status
declare -A EXPECTED=(
    # admin
    [admin:read:stranger]=401  [admin:read:user]=403  [admin:read:admin]=200  [admin:read:sysadmin]=200
    [admin:write:stranger]=401 [admin:write:user]=403 [admin:write:admin]=204 [admin:write:sysadmin]=204
    # users (write attempts to create an administrator, which only SysAdmin may grant)
    [users:read:stranger]=401  [users:read:user]=403  [users:read:admin]=200  [users:read:sysadmin]=200
    [users:write:stranger]=401 [users:write:user]=403 [users:write:admin]=403 [users:write:sysadmin]=200
    # apps
    [apps:read:stranger]=401   [apps:read:user]=200   [apps:read:admin]=200   [apps:read:sysadmin]=200
    [apps:write:stranger]=401  [apps:write:user]=201  [apps:write:admin]=201  [apps:write:sysadmin]=201
    # runners (write updates the SysAdmin-owned main runner)
    [runners:read:stranger]=401  [runners:read:user]=200  [runners:read:admin]=200  [runners:read:sysadmin]=200
    [runners:write:stranger]=401 [runners:write:user]=403 [runners:write:admin]=403 [runners:write:sysadmin]=204
    # installation (SysAdmin only)
    [installation:read:stranger]=401  [installation:read:user]=403  [installation:read:admin]=403  [installation:read:sysadmin]=200
    [installation:write:stranger]=403 [installation:write:user]=403 [installation:write:admin]=403 [installation:write:sysadmin]=200
    # api-keys
    [api-keys:read:stranger]=401  [api-keys:read:user]=200  [api-keys:read:admin]=200  [api-keys:read:sysadmin]=200
    [api-keys:write:stranger]=401 [api-keys:write:user]=200 [api-keys:write:admin]=200 [api-keys:write:sysadmin]=200
)

# 2. Run role-boundary checks across all 6 endpoint groups.
for role in "${ROLES[@]}"; do
    tok="${TOKENS[$role]}"

    # admin
    code=$(api_call "$tok" GET '/api/admin/settings/store')
    record_check admin read "$role" GET '/api/admin/settings/store' "${EXPECTED[admin:read:$role]}" "$code"

    code=$(api_call "$tok" PUT '/api/admin/settings/store' "$store_settings_json")
    record_check admin write "$role" PUT '/api/admin/settings/store' "${EXPECTED[admin:write:$role]}" "$code"

    # users
    code=$(api_call "$tok" GET '/api/admin/users')
    record_check users read "$role" GET '/api/admin/users' "${EXPECTED[users:read:$role]}" "$code"

    probe_email="ci-probe-${role}-${rand_id}@example.invalid"
    probe_pass="Aa1!$(openssl rand -base64 18 | tr -d '\n=')"
    code=$(api_call "$tok" POST '/api/admin/users' \
        "$(jq -n --arg e "$probe_email" --arg p "$probe_pass" '{email:$e,name:"CI Probe",password:$p,administrator:true,mustChangePassword:false}')")
    record_check users write "$role" POST '/api/admin/users' "${EXPECTED[users:write:$role]}" "$code"
    if [[ "$code" == 200 ]]; then
        probe_uid=$(jq -r '.userId // .UserId // empty' "$work/resp")
        [[ -n "$probe_uid" ]] && created_user_ids+=("$probe_uid:$probe_email")
    fi

    # apps
    code=$(api_call "$tok" GET '/api/apps')
    record_check apps read "$role" GET '/api/apps' "${EXPECTED[apps:read:$role]}" "$code"

    code=$(api_call "$tok" POST '/api/apps' \
        "$(jq -n --arg n "CI API Probe $role $rand_id" '{name:$n}')")
    record_check apps write "$role" POST '/api/apps' "${EXPECTED[apps:write:$role]}" "$code"
    if [[ "$code" == 201 || "$code" == 200 ]]; then
        probe_app_id=$(jq -r '.id // .Id // empty' "$work/resp")
        [[ -n "$probe_app_id" ]] && api_call "$tok" DELETE "/api/apps/$probe_app_id" >/dev/null || true
    fi

    # runners
    code=$(api_call "$tok" GET '/api/runners')
    record_check runners read "$role" GET '/api/runners' "${EXPECTED[runners:read:$role]}" "$code"

    code=$(api_call "$tok" PUT "/api/runners/$main_runner_id" "$runner_update_json")
    record_check runners write "$role" PUT "/api/runners/$main_runner_id" "${EXPECTED[runners:write:$role]}" "$code"

    # installation
    code=$(api_call "$tok" GET '/api/install/summary')
    record_check installation read "$role" GET '/api/install/summary' "${EXPECTED[installation:read:$role]}" "$code"

    code=$(api_call "$tok" POST '/api/install/checks')
    record_check installation write "$role" POST '/api/install/checks' "${EXPECTED[installation:write:$role]}" "$code"

    # api-keys
    code=$(api_call "$tok" GET '/api/ApiKeys')
    record_check api-keys read "$role" GET '/api/ApiKeys' "${EXPECTED[api-keys:read:$role]}" "$code"

    code=$(api_call "$tok" POST '/api/ApiKeys' \
        "$(jq -n --arg n "ci-probe-$role-$rand_id" '{name:$n,scope:1}')")
    record_check api-keys write "$role" POST '/api/ApiKeys' "${EXPECTED[api-keys:write:$role]}" "$code"
    if [[ "$code" == 200 || "$code" == 201 ]]; then
        probe_key_id=$(jq -r '.id // .Id // empty' "$work/resp")
        [[ -n "$probe_key_id" ]] && api_call "$tok" DELETE "/api/ApiKeys/$probe_key_id" >/dev/null || true
    fi
done

# 3. Catalog app lifecycle: install -> wait until running -> delete.
catalog_code=$(api_call "$sysadmin_token" GET '/api/catalog')
if [[ "$catalog_code" != 200 ]]; then
    printf 'FAIL %-13s %-5s %-8s GET /api/catalog -> got %s, expected 200\n' catalog list sysadmin "$catalog_code"
    fail_count=$((fail_count + 1))
else
    entry_json=$(jq -c '[.apps[] | select((.requiresNewerServer // false) == false and (.requiresNewerRunner // false) == false and (.installedAppId == null) and ((.permissions // []) | length == 0))][0] // [.apps[] | select((.requiresNewerServer // false) == false and (.requiresNewerRunner // false) == false and (.installedAppId == null))][0] // empty' "$work/resp")
    if [[ -z "$entry_json" ]]; then
        printf 'FAIL %-13s %-5s %-8s GET /api/catalog -> no installable app found\n' catalog list sysadmin
        fail_count=$((fail_count + 1))
    else
        cat_repo=$(jq -r '.repo' <<< "$entry_json")
        cat_folder=$(jq -r '.folder // ""' <<< "$entry_json")
        cat_commit=$(jq -r '.commit' <<< "$entry_json")
        cat_name=$(jq -r '.name' <<< "$entry_json")

        install_payload=$(jq -n \
            --arg repo "$cat_repo" \
            --arg folder "$cat_folder" \
            --arg commit "$cat_commit" \
            --arg name "CI Catalog $cat_name $rand_id" \
            --arg runnerId "$main_runner_id" \
            '{repo:$repo,folder:$folder,commit:$commit,name:$name,runnerId:$runnerId}')
        install_code=$(api_call "$sysadmin_token" POST '/api/catalog/install' "$install_payload")
        if [[ "$install_code" == 201 || "$install_code" == 200 ]]; then
            created_catalog_app_id=$(jq -r '.id // .Id // empty' "$work/resp")
            printf 'PASS %-13s %-5s %-8s POST /api/catalog/install (%s) -> %s\n' catalog install sysadmin "$cat_name" "$install_code"
            pass_count=$((pass_count + 1))

            deploy_code=$(api_call "$sysadmin_token" POST "/api/apps/$created_catalog_app_id/deploy")
            if [[ "$deploy_code" != 202 && "$deploy_code" != 200 ]]; then
                printf 'FAIL %-13s %-5s %-8s POST /api/apps/%s/deploy -> got %s, expected 202\n' catalog deploy sysadmin "$created_catalog_app_id" "$deploy_code"
                fail_count=$((fail_count + 1))
            else
                # Wait up to 300s for the catalog app to reach running.
                running=false
                last_status='unknown'
                for _ in $(seq 1 60); do
                    if [[ "$(api_call "$sysadmin_token" GET '/api/apps/status')" == 200 ]]; then
                        last_status=$(jq -r --arg id "$created_catalog_app_id" \
                            '[.[] | select((.id // .Id) == $id)][0] | (.liveStatus // .LiveStatus // "unknown")' "$work/resp")
                        if [[ "${last_status,,}" == "running" ]]; then
                            running=true
                            break
                        fi
                    fi
                    sleep 5
                done

                if [[ "$running" == true ]]; then
                    printf 'PASS %-13s %-5s %-8s %s reached running\n' catalog running sysadmin "$cat_name"
                    pass_count=$((pass_count + 1))
                else
                    printf 'FAIL %-13s %-5s %-8s %s did not reach running within 300s (last status: %s)\n' catalog running sysadmin "$cat_name" "$last_status"
                    fail_count=$((fail_count + 1))
                fi
            fi

            delete_code=$(api_call "$sysadmin_token" DELETE "/api/apps/$created_catalog_app_id")
            if [[ "$delete_code" == 204 || "$delete_code" == 200 ]]; then
                printf 'PASS %-13s %-5s %-8s DELETE /api/apps/%s -> %s\n' catalog delete sysadmin "$created_catalog_app_id" "$delete_code"
                pass_count=$((pass_count + 1))
                created_catalog_app_id=''
            else
                printf 'FAIL %-13s %-5s %-8s DELETE /api/apps/%s -> got %s, expected 204: %s\n' catalog delete sysadmin "$created_catalog_app_id" "$delete_code" "$(head -c 400 "$work/resp")"
                fail_count=$((fail_count + 1))
            fi
        else
            printf 'FAIL %-13s %-5s %-8s POST /api/catalog/install (%s) -> got %s, expected 201\n' catalog install sysadmin "$cat_name" "$install_code"
            fail_count=$((fail_count + 1))
        fi
    fi
fi

echo "API checks summary: $pass_count passed, $fail_count failed"
(( fail_count == 0 ))
