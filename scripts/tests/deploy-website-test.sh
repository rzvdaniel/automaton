#!/usr/bin/env bash
# Runs docker/production-host/automaton-deploy-website with fake curl and docker: it pulls, never builds, and refuses commits not on main.
set -euo pipefail
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
main=0123456789abcdef0123456789abcdef01234567
docs=89abcdef0123456789abcdef0123456789abcdef
dig=sha256:$(printf "ab%.0s" {1..32})
mkdir -p "$tmp/bin"
touch "$tmp/env" "$tmp/compose.yml"
cat > "$tmp/bin/curl" <<'FAKE'
#!/usr/bin/env bash
url="${*: -1}"
echo "curl $url" >> "$FAKE_LOG"
case "$url" in
  */compare/main...$FAKE_BAD) echo '{"status": "diverged"}' ;;
  */compare/main...*) echo '{"status": "behind"}' ;;
  *) exit 22 ;;
esac
FAKE
cat > "$tmp/bin/docker" <<'FAKE'
#!/usr/bin/env bash
echo "docker $* | image=${AUTOMATON_WEBSITE_IMAGE:-}" >> "$FAKE_LOG"
[[ "$*" != *"up -d"* || -z "${FAKE_UP_FAIL:-}" || "$AUTOMATON_WEBSITE_IMAGE" == *old* ]]
FAKE
if ! python3 -c 1 2>/dev/null; then printf '#!/usr/bin/env bash\nexec python "$@"\n' > "$tmp/bin/python3"; fi
chmod +x "$tmp/bin/"*
sed -e "s#^PATH=.*#PATH=\"$tmp/bin:$PATH\"#" -e "s#^env_file=.*#env_file=$tmp/env#" -e "s#^compose_file=.*#compose_file=$tmp/compose.yml#" \
  -e "s#^state_dir=.*#state_dir=$tmp/state#" "$repo/docker/production-host/automaton-deploy-website" > "$tmp/wrapper"
export FAKE_LOG="$tmp/log" FAKE_BAD=none
bash -n "$repo/docker/production-host/automaton-deploy-website"
image="ghcr.io/rzvdaniel/automaton-website@$dig"

bash "$tmp/wrapper" $main $docs $dig
grep -qx "docker pull $image | image=" "$FAKE_LOG"
grep -q "up -d --no-deps --no-build --pull never --wait website-green | image=$image" "$FAKE_LOG"
! grep -Eq 'docker (compose .* )?build|archive' "$FAKE_LOG"
grep -q "compare/main...$main" "$FAKE_LOG"; grep -q "compare/main...$docs" "$FAKE_LOG"
grep -qx "$image" "$tmp/state/current"

old=ghcr.io/rzvdaniel/automaton-website@sha256:old
printf '%s\n' "$old" > "$tmp/state/current"
if FAKE_UP_FAIL=1 bash "$tmp/wrapper" $main $docs $dig 2>/dev/null; then echo "unhealthy deploy reported success"; exit 1; fi
grep -q "up -d .* | image=$old" "$FAKE_LOG"
grep -qx "$old" "$tmp/state/current"

: > "$FAKE_LOG"
if FAKE_BAD=$docs bash "$tmp/wrapper" $main $docs $dig 2>/dev/null; then echo "docs commit not on main accepted"; exit 1; fi
if FAKE_BAD=$main bash "$tmp/wrapper" $main $docs $dig 2>/dev/null; then echo "main commit not on main accepted"; exit 1; fi
if bash "$tmp/wrapper" ghcr.io/evil/image:latest $docs $dig 2>/dev/null; then echo "image reference accepted"; exit 1; fi
if bash "$tmp/wrapper" $main $docs 2>/dev/null; then echo "missing digest accepted"; exit 1; fi
if bash "$tmp/wrapper" $main $docs sha256:abc 2>/dev/null; then echo "short digest accepted"; exit 1; fi
if bash "$tmp/wrapper" $main $docs ${dig}00 2>/dev/null; then echo "long digest accepted"; exit 1; fi
if bash "$tmp/wrapper" 0.2.170 2>/dev/null; then echo "version accepted"; exit 1; fi
if bash "$tmp/wrapper" ${main^^} $docs $dig 2>/dev/null; then echo "uppercase sha accepted"; exit 1; fi
! grep -q '^docker' "$FAKE_LOG"
grep -q 'build' "$repo/docker/production-host/docker-compose.website.yml" && { echo "compose file builds"; exit 1; }

step="$repo/scripts/ci/deploy-website-over-ssh.sh"
bash -n "$step"
mkdir -p "$tmp/keys"
cat > "$tmp/bin/ssh" <<'FAKE'
#!/usr/bin/env bash
echo "ssh ${*: -1}" >> "$FAKE_LOG"
echo "${FAKE_SSH_OUT:-ok}"; exit "${FAKE_SSH_STATUS:-0}"
FAKE
chmod +x "$tmp/bin/ssh"
export MAIN_SHA=$main DOCS_SHA=$docs IMAGE_DIGEST=$dig PROD_SSH_USER=u PROD_SSH_HOST=h WEBSITE_RESULT_FILE="$tmp/result"
: > "$FAKE_LOG"
PATH="$tmp/bin:$PATH" bash "$step" "$tmp/keys"
grep -qx "ssh sudo /usr/local/bin/automaton-deploy-website $main $docs $dig" "$FAKE_LOG"
grep -qx updated "$tmp/result"
out="$(FAKE_SSH_OUT=refused FAKE_SSH_STATUS=1 PATH="$tmp/bin:$PATH" bash "$step" "$tmp/keys")"
grep -q 'host wrapper is older than this workflow; the website was not updated' <<< "$out"
grep -qx wrapper-older "$tmp/result"
if FAKE_SSH_OUT="refused: not on main" FAKE_SSH_STATUS=1 PATH="$tmp/bin:$PATH" bash "$step" "$tmp/keys" >/dev/null; then echo "real wrapper refusal treated as old wrapper"; exit 1; fi
if FAKE_SSH_OUT="boom" FAKE_SSH_STATUS=1 PATH="$tmp/bin:$PATH" bash "$step" "$tmp/keys" >/dev/null; then echo "failure swallowed"; exit 1; fi
echo PASS
