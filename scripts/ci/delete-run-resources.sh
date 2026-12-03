#!/usr/bin/env bash
# Deletes every server and SSH key the install check of run $RUN_ID created (both paths of the parallel check, #2125).
# Needs hcloud and RUN_ID. Safe to repeat; the scripts delete their own server, this covers a failed or cancelled path.
set -uo pipefail
: "${RUN_ID:?}"
for id in $(hcloud server list -l "automaton-ci=true,run=$RUN_ID" -o json | jq -r '.[].id'); do hcloud server delete "$id"; done
for id in $(hcloud ssh-key list -l automaton-ci=true -o json | jq -r --arg r "automaton-ci-$RUN_ID-" '.[] | select(.name | startswith($r)) | .id'); do hcloud ssh-key delete "$id"; done
exit 0
