#!/usr/bin/env bash
# Sends the website deploy command to the production host. The host's forced-command wrapper is installed by update.sh from
# the release being deployed, so a deploy of a release older than this command form is refused before anything runs (#2353).
# Needs MAIN_SHA DOCS_SHA IMAGE_DIGEST PROD_SSH_USER PROD_SSH_HOST and the key files in $1 (key, known_hosts).
# Exit 0 with a notice when the wrapper is older; the outcome is written to $WEBSITE_RESULT_FILE (updated|wrapper-older).
set -uo pipefail
dir="$1"
result_file="${WEBSITE_RESULT_FILE:-/dev/null}"
output="$(ssh -n -i "$dir/key" -o IdentitiesOnly=yes -o BatchMode=yes -o StrictHostKeyChecking=yes \
  -o UserKnownHostsFile="$dir/known_hosts" "$PROD_SSH_USER@$PROD_SSH_HOST" \
  "sudo /usr/local/bin/automaton-deploy-website $MAIN_SHA $DOCS_SHA $IMAGE_DIGEST" 2>&1)"
status=$?
printf '%s\n' "$output"
if [[ $status -ne 0 && "$(tail -n1 <<< "$output")" == refused ]]; then
  echo "::warning::The host wrapper is older than this workflow; the website was not updated. The server update succeeded. Deploy a release that contains the new wrapper (or run Deploy website after it) to update the website."
  echo wrapper-older > "$result_file"
  exit 0
fi
[[ $status -eq 0 ]] && echo updated > "$result_file"
exit $status
