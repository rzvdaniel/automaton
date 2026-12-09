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
echo 'full-scan-test: ok'
