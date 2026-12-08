#!/usr/bin/env bash
# Proves two-factor sign-in on a real install (#2266): enrol, password-only gets a challenge and no session, a wrong code is
# refused, a right code signs in, a recovery code works once, reset-two-factor.sh turns it off, and GitHub sign-in is gone.
#
# Environment:
#   API_URL         Base URL of the API (e.g. https://api.ci.example)
#   ADMIN_EMAIL     Administrator email
#   ADMIN_PASSWORD  Administrator password (never printed)
#   RESET_COMMAND   Command that runs reset-two-factor.sh for ADMIN_EMAIL on the server (it gets the email as its last argument)
# Prints one PASS line per result with its duration; nothing passes or fails on a duration.
set -euo pipefail

API_URL="${API_URL:?API_URL is required}"
API_URL="${API_URL%/}"
ADMIN_EMAIL="${ADMIN_EMAIL:?ADMIN_EMAIL is required}"
ADMIN_PASSWORD="${ADMIN_PASSWORD:?ADMIN_PASSWORD is required}"
RESET_COMMAND="${RESET_COMMAND:?RESET_COMMAND is required}"

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
pass() { echo "PASS: $* ($(( SECONDS - started ))s)"; started=$SECONDS; }
started=$SECONDS

totp() { # totp SECRET [STEP_OFFSET]: RFC 6238, SHA-1, 6 digits, 30 s
    python3 -I -c '
import base64, hashlib, hmac, struct, sys, time
key = base64.b32decode(sys.argv[1].replace(" ", "").upper() + "=" * (-len(sys.argv[1].replace(" ", "")) % 8))
counter = int(time.time() // 30) + int(sys.argv[2])
digest = hmac.new(key, struct.pack(">Q", counter), hashlib.sha1).digest()
offset = digest[-1] & 15
print("%06d" % ((struct.unpack(">I", digest[offset:offset + 4])[0] & 0x7FFFFFFF) % 1000000))' "$1" "${2:-0}"
}

# post TOKEN PATH JSON: HTTP status on stdout, body in $work/resp; waits and retries while the rate limit answers 429 (at most 3 times).
post() {
    local token="$1" path="$2" body="$3" status try
    local args=(-sS -o "$work/resp" -w '%{http_code}' -X POST -H 'Content-Type: application/json' --data-binary "$body")
    [[ -z "$token" ]] || args+=(-H "Authorization: Bearer $token")
    for try in 1 2 3; do
        status=$(curl "${args[@]}" "$API_URL$path" || echo 000)
        [[ "$status" == 429 ]] || break
        echo "rate limited on $path, waiting 25s (attempt $try)" >&2
        sleep 25
    done
    printf '%s' "$status"
}

password_sign_in() { # leaves the response in $work/resp
    local status
    status=$(post '' /api/Account/LoginUser "$(jq -n --arg e "$ADMIN_EMAIL" --arg p "$ADMIN_PASSWORD" '{email:$e,password:$p}')")
    [[ "$status" == 200 ]] || fail "password sign-in returned HTTP $status"
}

second_step() { # second_step KIND CODE: HTTP status for the challenge in $work/challenge
    post '' /api/Account/two-factor "$(jq -n --arg c "$(cat "$work/challenge")" --arg k "$1" --arg v "$2" '{challenge:$c,kind:$k,code:$v}')"
}

take_challenge() {
    [[ "$(jq -r '.status' "$work/resp")" == challenge ]] || fail "password-only sign-in did not return a challenge"
    [[ -z "$(jq -r '.accessToken // empty' "$work/resp")" ]] || fail "password-only sign-in returned a session"
    jq -r '.challenge' "$work/resp" > "$work/challenge"
}

password_sign_in
[[ "$(jq -r '.status' "$work/resp")" == signedIn ]] || fail "the administrator already has two-factor on a fresh install"
token=$(jq -r '.accessToken // empty' "$work/resp")
[[ -n "$token" ]] || fail "sign-in returned no access token"

[[ "$(post "$token" /api/Account/two-factor/enrol '{}')" == 200 ]] || fail "starting enrolment failed"
secret=$(jq -r '.secret' "$work/resp")
[[ -n "$secret" && "$secret" != null ]] || fail "enrolment returned no secret"
confirm_step=$(( $(date +%s) / 30 ))
[[ "$(post "$token" /api/Account/two-factor/enrol/confirm "$(jq -n --arg c "$(totp "$secret")" '{code:$c}')")" == 200 ]] || fail "confirming enrolment with a right code failed"
mapfile -t recovery < <(jq -r '.recoveryCodes[]' "$work/resp")
(( ${#recovery[@]} >= 2 )) || fail "enrolment returned fewer than two recovery codes"
pass "enrolled the administrator and got ${#recovery[@]} recovery codes"

password_sign_in
take_challenge
pass "password only: a challenge and no session"

[[ "$(second_step totp "$(totp "$secret" 5)")" == 401 ]] || fail "a wrong code was not refused with 401"
pass "wrong code refused"

password_sign_in
take_challenge
until (( $(date +%s) / 30 > confirm_step )); do sleep 2; done
[[ "$(second_step totp "$(totp "$secret")")" == 200 ]] || fail "a right code did not sign in"
[[ -n "$(jq -r '.accessToken // empty' "$work/resp")" ]] || fail "a right code returned no session"
pass "right code signed in"

password_sign_in
take_challenge
[[ "$(second_step recoverycode "${recovery[0]}")" == 200 ]] || fail "a recovery code did not sign in"
pass "recovery code signed in"

password_sign_in
take_challenge
[[ "$(second_step recoverycode "${recovery[0]}")" == 401 ]] || fail "a used recovery code was not refused with 401"
pass "used recovery code refused"

eval "$RESET_COMMAND" '"$ADMIN_EMAIL"' >/dev/null || fail "reset-two-factor.sh failed"
password_sign_in
[[ "$(jq -r '.status' "$work/resp")" == signedIn && -n "$(jq -r '.accessToken // empty' "$work/resp")" ]] || fail "sign-in after the reset still asks for a second step"
pass "reset-two-factor.sh turned two-factor off"

[[ "$(curl -s -o /dev/null -w '%{http_code}' "$API_URL/auth/github/login")" == 404 ]] || fail "/auth/github/login does not answer 404"
pass "GitHub sign-in route answers 404"
