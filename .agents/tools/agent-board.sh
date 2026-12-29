#!/usr/bin/env bash
# Board helper for agent workflows (board AGENT_BOARD, default rzvdaniel/17). Uses the runner's `gh` login.
#   agent-board.sh move <owner/repo> <number> <Status> [--add]   move the card; --add puts a missing one on the board first
# Moving a card starts nothing. Flow state lives in the board Status only, never in labels.
set -euo pipefail
GH=${AGENT_GH:-gh}
BOARD=${AGENT_BOARD:-rzvdaniel/17}
OWNER=${BOARD%%/*}; NUM=${BOARD##*/}

items() { "$GH" project item-list "$NUM" --owner "$OWNER" --format json -L 200 \
  --jq '.items[]|select(.content.type=="Issue")|[.id,.content.repository,.content.number,.status]|@tsv'; }

move() { # repo number status [--add]
  local id pid f
  if [[ ${4:-} == --add ]]; then
    # Returns the existing card's id too. Use that id: the board list does not show a new card right away.
    id=$("$GH" project item-add "$NUM" --owner "$OWNER" --url "https://github.com/$1/issues/$2" --format json --jq .id)
  else
    # Read the whole list: an early awk exit would SIGPIPE gh and fail the pipeline under pipefail (#1941).
    id=$(items | awk -F'\t' -v r="$1" -v n="$2" '!f && $2==r && $3==n {print $1; f=1}')
  fi
  [[ -n $id ]] || { echo "card $1#$2 not on board" >&2; return 1; }
  pid=$("$GH" project view "$NUM" --owner "$OWNER" --format json --jq .id)
  f=$("$GH" project field-list "$NUM" --owner "$OWNER" --format json \
    --jq ".fields[]|select(.name==\"Status\")|[.id,(.options[]|select(.name==\"$3\")|.id)]|@tsv")
  [[ $f == *$'\t'* ]] || { echo "no status $3" >&2; return 1; }
  "$GH" project item-edit --id "$id" --project-id "$pid" --field-id "${f%%$'\t'*}" --single-select-option-id "${f#*$'\t'}" >/dev/null
}

case ${1:-} in
  move) move "${2:?repo}" "${3:?number}" "${4:?status}" "${5:-}" ;;
  *) echo "usage: agent-board.sh move <owner/repo> <number> <Status> [--add]" >&2; exit 2 ;;
esac
