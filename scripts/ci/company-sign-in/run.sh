#!/usr/bin/env bash
# Company sign-in check in CI (#2651): the API and Studio on two host names, a test OpenID Connect provider container,
# and the Playwright script smoke/checks/company-sign-in.check.ts. The same script runs against the test server with
# its own addresses (see the AUTOMATON_COMPANY_* variables in that file); this wrapper only builds the CI setup.
# Needs: PostgreSQL on localhost:5432 (database, user and password automaton/automaton/ci), RabbitMQ on localhost
# (automaton/automaton), docker, dotnet, node, and the three host names below pointing at 127.0.0.1. Studio and the API
# use .localhost names because the sign-in cookies are Secure and Chromium accepts those over plain HTTP.
# Passwords and secrets are generated per run and never printed.
set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
studio_host="studio.company-ci.localhost"; api_host="api.company-ci.localhost"; idp_host="idp.company-ci.test"
studio_url="http://$studio_host:5173"; api_url="http://$api_host:5091"; idp_url="https://$idp_host:8443"
work="$(mktemp -d)"; pids=()

for host in "$studio_host" "$api_host" "$idp_host"; do
  getent hosts "$host" >/dev/null || { echo "$host does not resolve; add it to /etc/hosts as 127.0.0.1" >&2; exit 1; }
done

cleanup() {
  for pid in "${pids[@]:-}"; do [[ -n "$pid" ]] && kill "$pid" 2>/dev/null || true; done
  docker rm -f company-sign-in-provider >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

rand() { openssl rand -hex 12; }
admin_email="admin-$(rand)@example.test"; admin_password="Ci-$(rand)-aA1!"
client_secret="$(rand)"; person_email="person-$(rand)@example.test"; tenant="00000000-0000-4000-8000-000000000001"; client_id="ci-client"

mkdir -p "$work/certs"
openssl req -x509 -newkey rsa:2048 -nodes -keyout "$work/certs/tls.key" -out "$work/certs/tls.crt" -days 1 \
  -subj "/CN=$idp_host" -addext "subjectAltName=DNS:$idp_host" 2>/dev/null
chmod 644 "$work/certs/tls.key" "$work/certs/tls.crt"

docker build -q -t company-sign-in-provider "$repo/scripts/ci/company-sign-in" >/dev/null
docker run -d --name company-sign-in-provider -p 8443:8443 -v "$work/certs:/certs:ro" \
  -e PROVIDER_ORIGIN="$idp_url" -e PROVIDER_TENANT="$tenant" -e PROVIDER_CLIENT_ID="$client_id" \
  -e PROVIDER_CLIENT_SECRET="$client_secret" -e PROVIDER_PERSON_EMAIL="$person_email" company-sign-in-provider >/dev/null

export SSL_CERT_FILE="$work/certs/tls.crt"
export ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="http://0.0.0.0:5091"
export ConnectionStrings__PostgreSqlConnection="Host=localhost;Port=5432;Database=automaton;Username=automaton;Password=ci"
export AppConfig__WebsiteUrl="$studio_url" AppConfig__ApiUrl="$api_url" JwtOptions__Issuer="$api_url"
export Cors__AllowedOrigins__0="$studio_url"
export CompanySignIn__MicrosoftAuthority="$idp_url/{tenant}/v2.0"
export AuthenticationSettings__RsaSettings__IsIssuer=true
AuthenticationSettings__RsaSettings__RsaPrivateKey="$(node "$repo/scripts/ci/company-sign-in/rsa-key-xml.mjs")"
export AuthenticationSettings__RsaSettings__RsaPrivateKey
export AuthenticationSettings__RsaSettings__RsaPublicKey="$AuthenticationSettings__RsaSettings__RsaPrivateKey"
export Bootstrap__Token="" Bootstrap__TokenFile=""

dotnet run --project "$repo/src/Automaton.Api" -c Release --no-launch-profile >"$work/api.log" 2>&1 &
pids+=($!)
for _ in $(seq 1 120); do
  curl -fs -o /dev/null "$api_url/api/Install/status" && break
  kill -0 "${pids[0]}" 2>/dev/null || { echo "the API stopped:" >&2; tail -n 30 "$work/api.log" >&2; exit 1; }
  sleep 2
done
curl -fs -o /dev/null "$api_url/api/Install/status" || { echo "the API did not start:" >&2; tail -n 30 "$work/api.log" >&2; exit 1; }

install_body="$(node -e 'console.log(JSON.stringify({name:"CI Administrator",email:process.argv[1],password:process.argv[2]}))' "$admin_email" "$admin_password")"
curl -fs -o /dev/null -H 'content-type: application/json' -d "$install_body" "$api_url/api/Install" \
  || { echo "creating the first administrator failed; API log tail:" >&2; tail -n 30 "$work/api.log" >&2; exit 1; }

cd "$repo/src/automaton-studio-vue"
[[ -d node_modules ]] || npm ci --no-audit --no-fund >/dev/null
VITE_API_BASE_URL="$api_url" __VITE_ADDITIONAL_SERVER_ALLOWED_HOSTS="$studio_host" \
  node_modules/.bin/vite --host 0.0.0.0 --port 5173 --strictPort >"$work/studio.log" 2>&1 &
pids+=($!)
for _ in $(seq 1 60); do curl -fs -o /dev/null "$studio_url/" && break; sleep 1; done

export AUTOMATON_TEST_STUDIO_URL="$studio_url" AUTOMATON_COMPANY_API_URL="$api_url" AUTOMATON_COMPANY_PROVIDER_URL="$idp_url"
export AUTOMATON_COMPANY_TENANT="$tenant" AUTOMATON_COMPANY_CLIENT_ID="$client_id" AUTOMATON_COMPANY_CLIENT_SECRET="$client_secret"
export AUTOMATON_COMPANY_PERSON_EMAIL="$person_email" AUTOMATON_COMPANY_STOP_PROVIDER="docker stop company-sign-in-provider"
export AUTOMATON_TEST_ADMIN_EMAIL="$admin_email" AUTOMATON_TEST_ADMIN_PASSWORD="$admin_password"
export NODE_TLS_REJECT_UNAUTHORIZED=0 AUTOMATON_SMOKE_DIR="${AUTOMATON_SMOKE_DIR:-$repo/src/automaton-studio-vue/smoke-results}"
status=0
npx playwright test --config smoke/company-sign-in.config.ts || status=$?
[[ $status -eq 0 ]] || { echo "API log tail:" >&2; tail -n 40 "$work/api.log" >&2; }
exit $status
