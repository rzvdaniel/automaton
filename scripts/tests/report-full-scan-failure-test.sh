#!/usr/bin/env bash
# The report script files one issue, then comments on it instead of filing a duplicate (#2299).
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
cat > "$work/gh" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$STUB_LOG"
if [[ "$1 $2" == "issue list" ]]; then [[ -f "$STUB_LOG.created" ]] && echo 7 || true; exit 0; fi
[[ "$1 $2" == "issue create" ]] && touch "$STUB_LOG.created"
exit 0
GH
chmod +x "$work/gh"
export GH_BIN="$work/gh" STUB_LOG="$work/log" REPO=o/r RUN_URL=https://example/run/1
bash "$here/ci/report-full-scan-failure.sh" >/dev/null
bash "$here/ci/report-full-scan-failure.sh" >/dev/null
[[ $(grep -c '^issue create' "$work/log") == 1 ]] || { echo 'expected exactly one issue create'; exit 1; }
[[ $(grep -c '^issue comment 7' "$work/log") == 1 ]] || { echo 'expected one comment on the existing issue'; exit 1; }
echo 'report-full-scan-failure-test: ok'
