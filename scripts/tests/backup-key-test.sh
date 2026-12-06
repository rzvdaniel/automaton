#!/usr/bin/env bash
# The private backup key stays off the server: with backup-recipient present and backup-key absent, backup.sh never
# creates a key pair and keeps the same recipient; a first key is handed to setup and removed once confirmed.
# Runs initialize_backup_key from docker/install/backup.sh against a fake docker; touches only a temp directory.
#   scripts/tests/backup-key-test.sh
set -euo pipefail
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

mkdir "$work/bin"
cat > "$work/bin/docker" <<'WRAP'
#!/usr/bin/env bash
echo "$*" >> "$FAKE_DOCKER_LOG"
case "$*" in
  *age-keygen\ -o*) while [[ $1 != -v ]]; do shift; done; dir=${2%%:/keys*}
     printf '# public key: age1newrecipient0000\nAGE-SECRET-KEY-1TESTSECRET\n' > "$dir/.backup-key.partial"
     echo 'Public key: age1newrecipient0000' >&2 ;;
  *age-keygen\ -y*) echo age1fromidentity0000 ;;
esac
WRAP
chmod +x "$work/bin/docker"
export PATH="$work/bin:$PATH" FAKE_DOCKER_LOG="$work/docker.log"

source <(sed -n '/^initialize_backup_key() {/,/^}/p' "$repo/docker/install/backup.sh")
key_handover_dir=$work/h0
source <(sed -n "/^offer_key_to_setup() {/,/^}/p" "$repo/docker/install/backup.sh")
age_image=example.invalid/age@sha256:$(printf 'a%.0s' {1..64})

# Existing server: recipient present, private key already removed.
config_dir=$work/existing; mkdir -p "$config_dir/secrets"
echo age1existingrecipient0000 > "$config_dir/backup-recipient"
recipient_file=$config_dir/backup-recipient identity_file=$config_dir/secrets/backup-key
for _ in 1 2; do out=$(initialize_backup_key 2>&1) || fail "existing recipient without key was rejected: $out"; done
[[ $(cat "$recipient_file") == age1existingrecipient0000 ]] || fail 'the recipient changed'
[[ ! -e $identity_file ]] || fail 'a private key appeared on disk'
! grep -q age-keygen "$work/docker.log" 2>/dev/null || fail 'a key pair was generated'

# Unattended run (nightly, Studio, update) with no key at all: never prints the key, keeps it 0600 on disk.
config_dir=$work/unattended; mkdir -p "$config_dir"
recipient_file=$config_dir/backup-recipient identity_file=$config_dir/secrets/backup-key
out=$(initialize_backup_key 2>&1) || fail "unattended generation failed: $out"
! grep -q AGE-SECRET-KEY <<< "$out" || fail 'an unattended run printed the private key'
[[ $(stat -c %a "$identity_file") == 600 ]] || fail 'the unattended key is not 0600 on disk'

# Fresh install: never printed; a copy waits in the handover folder until setup confirms it.
config_dir=$work/fresh; mkdir -p "$config_dir"
recipient_file=$config_dir/backup-recipient identity_file=$config_dir/secrets/backup-key
key_handover_dir=$work/handover
source <(sed -n '/^offer_key_to_setup() {/,/^}/p;/^remove_confirmed_key() {/,/^}/p' "$repo/docker/install/backup.sh")
out=$(initialize_backup_key 2>&1) || fail "fresh key generation failed: $out"
! grep -q AGE-SECRET-KEY <<< "$out" || fail 'the key was printed'
[[ $(cat "$recipient_file") == age1newrecipient0000 ]] || fail 'wrong recipient written'
grep -q AGE-SECRET-KEY-1TESTSECRET "$key_handover_dir/backup-key" || fail 'no handover copy'
remove_confirmed_key
[[ -e $identity_file ]] || fail 'the key was removed before confirmation'
touch "$key_handover_dir/confirmed"
remove_confirmed_key
[[ -z $(grep -rl AGE-SECRET-KEY "$config_dir" "$key_handover_dir" 2>/dev/null || true) ]] || fail 'a private key stayed on disk after confirmation'
! grep -qF AGE-SECRET-KEY-1TESTSECRET "$work/docker.log" || fail 'the pasted key text reached the docker log'
! grep -rqF AGE-SECRET-KEY-1TESTSECRET "$work/backups" 2>/dev/null || fail 'the key text reached the backup folder'
# Removed by hand before confirming (#2208): neither the shown command nor removing only the original leaves a copy.
source <(sed -n '/^write_status() {/,/^PY$/p' "$repo/docker/install/backup.sh"; echo '}')
printf '#!/usr/bin/env bash\n' > "$work/bin/systemctl"; chmod +x "$work/bin/systemctl"
backup_root=$work/backups keep=7 configured_keep=7 nightly_time=03:00
for how in shown-command original-only; do
    config_dir=$work/$how; mkdir -p "$config_dir"
    recipient_file=$config_dir/backup-recipient identity_file=$config_dir/secrets/backup-key
    status_dir=$config_dir/status key_handover_dir=$config_dir/handover
    initialize_backup_key > /dev/null 2>&1 || fail "$how: key generation failed"
    write_status true ''
    [[ -s $key_handover_dir/backup-key ]] || fail "$how: no handover copy before removal"
    if [[ $how == shown-command ]]; then
        command=$(python3 -c 'import json, sys; print(json.load(open(sys.argv[1]))["backupKeyRemoveCommand"])' "$status_dir/backup.json")
        [[ $command == 'sudo '* ]] || fail "unexpected remove command: $command"
        eval "${command#sudo }"
    else
        rm "$identity_file"
        write_status true ''
    fi
    [[ ! -e $identity_file && ! -e $key_handover_dir/backup-key ]] || fail "$how: a private key copy stayed on disk"
done
echo 'backup-key-test: ok'
