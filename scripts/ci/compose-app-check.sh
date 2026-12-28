#!/usr/bin/env bash
set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
api_url="https://localhost:5091"; work="$(mktemp -d)"; pids=(); started=$SECONDS
export HOME="$work/home"; mkdir -p "$HOME" "$work/ws"; chmod 777 "$work/ws"
cli="$work/cli/automaton"; runner_name="compose-check-runner"; broker_name="compose-check-broker"

rand() { openssl rand -hex 12; }
admin_email="admin-$(rand)@example.test"; admin_password="Ci-$(rand)-aA1!"
step() { echo "== $* ($((SECONDS - started))s)"; }
runner_id() { docker ps -q --filter "name=^$runner_name$"; }
app_id() { "$cli" apps | awk -F'\t' -v name="$1" '$2 == name { print $1 }'; }
web() { docker ps -q --filter label=com.docker.compose.service=web | head -n1; }
images() { docker ps --filter label=com.docker.compose.service --format '{{.Image}}' | sort | xargs; }
code() { local pid; pid=$(docker inspect -f '{{.State.Pid}}' "$1"); sudo nsenter -t "$pid" -n curl -s -m 5 -o /dev/null -w '%{http_code}' http://127.0.0.1:8080/ || true; }
opens() { for _ in $(seq 1 36); do local c; c=$(web); [[ -n "$c" && "$(code "$c")" == 200 ]] && return 0; sleep 5; done; fail "$1: the app does not open"; }
pinned() { ! docker logs "$runner_name" 2>&1 | grep -q 'Could not read the images' || fail "$1: the Runner could not read the images of the running app"; }
closed() { for _ in $(seq 1 36); do [[ -z "$(web)" ]] && return 0; sleep 5; done; fail "$1: the app still runs"; }
fail() {
    echo "FAIL: $*" >&2
    echo "-- server log lines about the app" >&2
    grep -iE 'compose|runner|deploy|restart|network' "$work/api.log" | tail -n 40 | sed -E 's/(key|token|password|secret)[=:" ]+[^ ",]+/\1=***/Ig' >&2 || true
    echo "-- server errors" >&2
    grep -A14 -E 'Runner operation failed|SubscribeExecutor. An exception|responded 500' "$work/api.log" | head -n 60 | cut -c1-300 | sed -E 's/(key|token|password|secret)[=:" ]+[^ ",]+/\1=***/Ig' >&2 || true
    echo "-- Runner log lines about the app" >&2
    docker logs --tail 400 "$runner_name" 2>&1 | tail -n 40 | sed -E 's/(key|token|password|secret)[=:" ]+[^ ",]+/\1=***/Ig' >&2 || true
    exit 1
}
cleanup() {
    for pid in "${pids[@]:-}"; do [[ -n "$pid" ]] && kill "$pid" 2>/dev/null || true; done
    docker ps -aq --filter label=com.docker.compose.service | xargs -r docker rm -f >/dev/null 2>&1 || true
    docker rm -f "$runner_name" "$broker_name" >/dev/null 2>&1 || true
    docker network ls -q --filter name=automaton-workload- | xargs -r docker network rm >/dev/null 2>&1 || true
    sudo rm -rf "$work"
}
trap cleanup EXIT

step 'Start the message broker'
tls="$work/tls"; mkdir "$tls"
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj '/CN=Compose check CA' -keyout "$tls/ca.key" -out "$tls/ca.pem" 2>/dev/null
openssl req -newkey rsa:2048 -nodes -subj '/CN=localhost' -keyout "$tls/server.key" -out "$tls/server.csr" 2>/dev/null
openssl x509 -req -in "$tls/server.csr" -CA "$tls/ca.pem" -CAkey "$tls/ca.key" -CAcreateserial -days 2 -extfile <(printf 'subjectAltName=DNS:localhost\ncrlDistributionPoints=URI:http://127.0.0.1:5099/ca.crl') -out "$tls/server.pem" 2>/dev/null
mkdir "$tls/crl"; : >"$tls/index.txt"
openssl ca -gencrl -config <(printf '[ca]\ndefault_ca=d\n[d]\ndatabase=%s\ndefault_md=sha256\ndefault_crl_days=2\n' "$tls/index.txt") -keyfile "$tls/ca.key" -cert "$tls/ca.pem" -out "$tls/ca.crl.pem" 2>/dev/null
openssl crl -in "$tls/ca.crl.pem" -outform DER -out "$tls/crl/ca.crl"
python3 -m http.server 5099 --bind 127.0.0.1 --directory "$tls/crl" >/dev/null 2>&1 &
pids+=($!)
cat /etc/ssl/certs/ca-certificates.crt "$tls/ca.pem" >"$tls/bundle.pem"
printf '%s\n' 'listeners.tcp.default = 5672' 'listeners.ssl.default = 5671' 'ssl_options.cacertfile = /tls/ca.pem' 'ssl_options.certfile = /tls/server.pem' 'ssl_options.keyfile = /tls/server.key' 'ssl_options.verify = verify_none' 'ssl_options.fail_if_no_peer_cert = false' >"$tls/rabbitmq.conf"
chmod 755 "$work" "$tls"; chmod 644 "$tls"/*.*
export SSL_CERT_FILE="$tls/bundle.pem" CURL_CA_BUNDLE="$tls/bundle.pem"
docker run -d --name "$broker_name" -p 127.0.0.1:5671:5671 -p 127.0.0.1:5672:5672 -p 127.0.0.1:15672:15672 -e RABBITMQ_DEFAULT_USER=automaton -e RABBITMQ_DEFAULT_PASS=automaton \
    -v "$tls:/tls:ro" -v "$tls/rabbitmq.conf:/etc/rabbitmq/conf.d/20-check.conf:ro" rabbitmq:3.13-management >/dev/null
for _ in $(seq 1 60); do curl -fs -u automaton:automaton -o /dev/null http://127.0.0.1:15672/api/overview && break; sleep 1; done
curl -fs -u automaton:automaton -o /dev/null http://127.0.0.1:15672/api/overview || fail 'the message broker did not start'

step 'Start the server'
export ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="https://0.0.0.0:5091" Kestrel__Certificates__Default__Path="$tls/server.pem" Kestrel__Certificates__Default__KeyPath="$tls/server.key"
export ConnectionStrings__PostgreSqlConnection="Host=localhost;Port=5432;Database=automaton;Username=automaton;Password=ci"
export RabbitMq__Host=127.0.0.1 RabbitMq__Username=automaton RabbitMq__Password=automaton RabbitMq__ManagementUrl="http://127.0.0.1:15672/"
export HostedRunnerRabbitMq__Host=localhost HostedRunnerRabbitMq__Port=5671 HostedRunnerRabbitMq__TlsEnabled=true HostedRunnerRabbitMq__TlsServerName=localhost
export AppConfig__WebsiteUrl="http://127.0.0.1:5173" AppConfig__ApiUrl="$api_url" JwtOptions__Issuer="$api_url"
export AuthenticationSettings__RsaSettings__IsIssuer=true
AuthenticationSettings__RsaSettings__RsaPrivateKey="$(node "$repo/scripts/ci/company-sign-in/rsa-key-xml.mjs")"
export AuthenticationSettings__RsaSettings__RsaPrivateKey
export AuthenticationSettings__RsaSettings__RsaPublicKey="$AuthenticationSettings__RsaSettings__RsaPrivateKey"
export Bootstrap__Token="" Bootstrap__TokenFile="" RateLimiting__RunnerApi__PermitLimit=1000000
dotnet run --project "$repo/src/Automaton.Api" -c Release --no-launch-profile >"$work/api.log" 2>&1 &
api_pid=$!; pids+=("$api_pid")
for _ in $(seq 1 120); do
    curl -fs -o /dev/null "$api_url/api/Install/status" && break
    kill -0 "$api_pid" 2>/dev/null || fail 'the server stopped'
    sleep 2
done
curl -fs -o /dev/null "$api_url/api/Install/status" || fail 'the server did not start'
install_body="$(node -e 'console.log(JSON.stringify({name:"CI Administrator",email:process.argv[1],password:process.argv[2]}))' "$admin_email" "$admin_password")"
curl -fs -o /dev/null -H 'content-type: application/json' -d "$install_body" "$api_url/api/Install" || fail 'creating the first administrator failed'
unset AuthenticationSettings__RsaSettings__RsaPrivateKey AuthenticationSettings__RsaSettings__RsaPublicKey

step 'Build the CLI and the Runner image'
dotnet publish "$repo/src/Automaton.Cli" -c Release -o "$work/cli" >/dev/null
docker build -q -t compose-check-runner -f "$repo/src/Automaton.Runner/Dockerfile" "$repo" >/dev/null
js() { node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{const j=JSON.parse(s);console.log(eval(process.argv[1])||"")})' "$1"; }
token="$(curl -fs -H 'content-type: application/json' -d "{\"email\":\"$admin_email\",\"password\":\"$admin_password\"}" "$api_url/api/Account/LoginUser" | js 'j.accessToken||j.token')" || true
[[ -n "$token" ]] || fail 'signing in as the administrator failed'
dev_key="$(curl -fs -H "authorization: Bearer $token" -H 'content-type: application/json' -d "{\"name\":\"ci-cli-$(rand)\",\"scope\":7}" "$api_url/api/ApiKeys" | js 'j.apiKey')" || true
[[ -n "$dev_key" ]] || fail 'could not create the CLI API key'
"$cli" login --server "$api_url" --key "$dev_key" >/dev/null

step 'Start the Runner'
"$cli" runners install --name compose-check --print-command --yes --timeout 600 </dev/null >"$work/install.out" 2>/dev/null &
pids+=($!)
enrollment=""
for _ in $(seq 1 30); do
    enrollment="$(grep -o "AUTOMATON_ENROLLMENT_TOKEN='[^']*'" "$work/install.out" 2>/dev/null | head -n1 | sed "s/.*='//; s/'$//")"|| true
    [[ -n "$enrollment" ]] && break; sleep 1
done
[[ -n "$enrollment" ]] || fail 'the server gave no Runner enrollment token'
env_of() { grep -o "$1='[^']*'" "$work/install.out" | head -n1 | sed "s/.*='//; s/'$//" || true; }
installation="$(env_of AUTOMATON_RUNNER_INSTALLATION_ID)"; purpose="$(env_of AUTOMATON_RUNNER_PURPOSE)"; profile="$(env_of AUTOMATON_RUNNER_APPLICATION_PROFILE)"
docker run -d --name "$runner_name" --restart unless-stopped --group-add "$(stat -c %g /var/run/docker.sock)" --network host -v /var/run/docker.sock:/var/run/docker.sock -v "$work/ws:/automaton/workspace" -v "$tls/bundle.pem:/tls/bundle.pem:ro" -e SSL_CERT_FILE=/tls/bundle.pem \
    -e AUTOMATON_SERVER_URL="$api_url" -e AUTOMATON_ENROLLMENT_TOKEN="$enrollment" -e AUTOMATON_RUNNER_INSTALLATION_ID="$installation" -e AUTOMATON_RUNNER_PURPOSE="$purpose" -e AUTOMATON_RUNNER_APPLICATION_PROFILE="$profile" -e AUTOMATON_RUNNER_CAPABILITIES=ApplicationHosting,WorkflowExecution,ManagedContainerExecution -e AUTOMATON_RUNNER_NAME=compose-check \
    -e AUTOMATON_WORKSPACE_ROOT=/automaton/workspace -e AUTOMATON_HOST_WORKSPACE_ROOT="$work/ws" -e DOTNET_ENVIRONMENT=Development \
    compose-check-runner /app/docker-entrypoint.sh >/dev/null
for _ in $(seq 1 60); do "$cli" runners | grep -qw connected && break; sleep 3; done
"$cli" runners | grep -qw connected || fail 'the Runner did not connect'
listening() { curl -fs -u automaton:automaton http://127.0.0.1:15672/api/queues | js 'j.filter(q=>q.name.startsWith("automaton.runner-")&&q.consumers>0).length'; }
for _ in $(seq 1 60); do [[ "$(listening)" -ge 2 ]] && break; sleep 1; done
[[ "$(listening)" -ge 2 ]] || fail 'the Runner does not listen to its queues'
docker exec "$runner_name" touch /app/config/app-networks-off

mkdir "$work/app" "$work/store" "$work/src"
printf '%s\n' 'services:' '  web:' '    image: nginxinc/nginx-unprivileged:alpine' '    ports:' '      - "8080"' '  helper:' '    image: busybox:stable' '    command: ["sleep", "3600"]' > "$work/src/app.yaml"
printf '%s\n' 'services:' '  store:' '    image: busybox:stable' '    command: ["httpd", "-f", "-p", "8080"]' '    ports:' '      - "8080"' '    volumes:' '      - data:/data' 'volumes:' '  data:' > "$work/src/store.yaml"
for name in app store; do
    "$cli" import-compose "$work/src/$name.yaml" --out "$work/$name" --name "CI Compose $name" </dev/null >/dev/null
    (cd "$work/$name" && "$cli" create </dev/null >/dev/null)
done

step 'Deploy'
(cd "$work/store" && timeout 300 "$cli" deploy --non-interactive </dev/null >"$work/store.log" 2>&1) || { tail -n 20 "$work/store.log" >&2; fail 'deploying the data app'; }
(cd "$work/app" && timeout 300 "$cli" deploy --non-interactive </dev/null >"$work/deploy.log" 2>&1) || { tail -n 20 "$work/deploy.log" >&2; fail 'deploy'; }
opens Deploy
before="$(images)"; id="$(app_id 'CI Compose app')"; store_id="$(app_id 'CI Compose store')"
[[ -n "$id" && -n "$store_id" ]] || fail 'the apps are not listed'

step 'Pause'
"$cli" apps pause "$id" </dev/null >/dev/null
closed Pause; pinned Pause

step 'Resume'
"$cli" apps resume "$id" </dev/null >/dev/null
opens Resume
[[ "$(images)" == "$before" ]] || fail "Resume: the images changed ($(images))"

step 'Restart without a deployment'
started_at() { docker inspect -f '{{.State.StartedAt}}' "$(web)" 2>/dev/null; }
restarted() { for _ in $(seq 1 36); do [[ "$(started_at)" != "$1" ]] && return 0; sleep 5; done; fail "$2: the app was not restarted"; }
t0="$(started_at)"
grant="$(curl -fs -H "authorization: Bearer $token" -H 'content-type: application/json' -d "{\"granteeAppId\":\"$id\",\"volume\":\"data\"}" "$api_url/api/apps/$store_id/data-grants")" \
    || fail 'Restart: the server refused the data grant'
grant_id="$(node -e 'const j=JSON.parse(process.argv[1]);console.log((j.grantedOut[0]||{}).id||"")' "$grant")"
restarted "$t0" Restart; opens Restart
[[ "$(images)" == "$before" ]] || fail "Restart: the images changed ($(images))"
t1="$(started_at)"
curl -fs -X DELETE -H "authorization: Bearer $token" "$api_url/api/apps/$store_id/data-grants/$grant_id" >/dev/null || fail 'Restart: the server refused to remove the grant'
restarted "$t1" 'Restart after removing the grant'; opens 'Restart after removing the grant'; pinned Restart

step 'Move'
[[ -n "$(docker port "$(web)")" ]] || fail 'Move: with app networks off the app publishes no port'
docker exec "$runner_name" rm -f /app/config/app-networks-off
docker restart "$runner_name" >/dev/null
for _ in $(seq 1 60); do [[ -z "$(docker port "$(web)" 2>/dev/null)" ]] && docker inspect -f '{{range $n, $_ := .NetworkSettings.Networks}}{{$n}} {{end}}' "$(web)" | grep -q 'automaton-workload-' && break; sleep 5; done
networks="$(docker inspect -f '{{range $n, $_ := .NetworkSettings.Networks}}{{$n}} {{end}}' "$(web)")"
[[ "$networks" =~ ^automaton-workload-[0-9a-f]+\ $ && -z "$(docker port "$(web)")" ]] || fail "Move: the app is on '$networks' or publishes a port"
opens Move
echo "PASS: the Compose app deployed, paused, resumed, restarted and moved in $((SECONDS - started)) seconds"
