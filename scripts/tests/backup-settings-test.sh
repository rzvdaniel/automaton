#!/usr/bin/env bash
# Backup settings in backup.sh: defaults, a saved number and time that survive the updater's plain
# --install-timer, the minimum of 3, pruning with the saved number, and the generated timer. No Docker needed.
#   scripts/tests/backup-settings-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

min_keep=3
max_safety_backups=3
source <(sed -n '/^# settings:begin/,/^# settings:end/p' "$repo/docker/install/backup.sh")
file=$work/backup-settings

keep='' ; load_settings "$file"
[[ $keep == 7 && $nightly_time == 03:00 ]] || fail "defaults are 7 and 03:00, got $keep $nightly_time"

save_settings "$file" 14 01:00
keep='' ; load_settings "$file"
[[ $keep == 14 && $nightly_time == 01:00 ]] || fail "saved values lost, got $keep $nightly_time"
keep=5 ; load_settings "$file"
[[ $keep == 5 && $configured_keep == 14 ]] || fail '--keep must win for pruning but the status must show the saved number'

printf 'keep=2\ntime=25:99\n' > "$file"
keep='' ; load_settings "$file"
[[ $keep == 7 && $nightly_time == 03:00 ]] || fail 'invalid saved values must fall back to the defaults'

for bad in 2 0 -1 abc '' 1000; do valid_keep "$bad" && fail "keep '$bad' must be refused"; done
for ok in 3 7 365; do valid_keep "$ok" || fail "keep '$ok' must be accepted"; done
for bad in 24:00 3:00 03:60 '03:00:00' abc ''; do valid_time "$bad" && fail "time '$bad' must be refused"; done
for ok in 00:00 01:00 23:59; do valid_time "$ok" || fail "time '$ok' must be accepted"; done

# Pruning keeps the saved number: run the real rotation lines against a fake backup directory.
backup_root=$work/nightly; mkdir -p "$backup_root"
name_pattern='^automaton-[0-9]{8}T[0-9]{6}Z$'
for day in 01 02 03 04 05 06; do mkdir "$backup_root/automaton-202611${day}T030000Z"; : > "$backup_root/automaton-202611${day}T030000Z.tar.age"; done
list_backups() { find "$backup_root" -mindepth 1 -maxdepth 1 -type d -printf '%f\n' | sort -r; }
save_settings "$file" 4 03:00; keep=''; load_settings "$file"
eval "$(sed -n '/Rotate only backups this script created/,/^    done$/p' "$repo/docker/install/backup.sh" | sed 's/^    //')"
[[ $(list_backups | wc -l) == 4 ]] || fail "expected 4 backups kept, found $(list_backups | wc -l)"
[[ $(list_backups | head -1) == automaton-20261106T030000Z && ! -e $backup_root/automaton-20261101T030000Z.tar.age ]] || fail 'the oldest backups were not the ones removed'

# Safety backups do not push out nightly ones and only the newest 3 stay.
for day in 07 08 09 10 11; do mkdir "$backup_root/automaton-202611${day}T030000Z"; touch "$backup_root/automaton-202611${day}T030000Z/safety"; done
mkdir "$backup_root/automaton-20261112T030000Z"
eval "$(sed -n '/Rotate only backups this script created/,/^    done$/p' "$repo/docker/install/backup.sh" | sed 's/^    //')"
[[ $(find "$backup_root" -name safety | wc -l) == 3 ]] || fail 'expected 3 safety backups kept'
[[ $(find "$backup_root" -mindepth 1 -maxdepth 1 -type d | wc -l) == 7 ]] || fail 'the 4 saved nightly backups must all remain'
[[ -f $backup_root/automaton-20261111T030000Z/safety && ! -e $backup_root/automaton-20261107T030000Z ]] || fail 'the oldest safety backups were not the ones removed'

grep -q 'OnCalendar=\*-\*-\* \$nightly_time:00' "$repo/docker/install/backup.sh" || fail 'the timer does not use the saved time'
! grep -q -- '--keep \$keep' "$repo/docker/install/backup.sh" || fail 'the service unit must not pin the number of backups'
echo 'backup settings OK'
