# Deploy production from GitHub

The **Deploy production** workflow (`.github/workflows/deploy-production.yml`) updates the production server over SSH after the owner approves. The run page shows the version, who started it and who approved it. Agents never hold the production key: it lives only in the `production` environment.

After every run, approved or not, a final **Notify the owner** job writes the result (version, the AI check, the pull requests shipped, the deploy result) to the run summary. It opens an issue assigned to the repository owner ("Production deploy X: needs attention") only when the deploy or its report did not succeed, so GitHub sends the owner an email or push; a clean deploy opens none. It needs no secret. Close these issues when read.

It runs `sudo /usr/bin/bash /opt/automaton-server/update.sh --version server-v<version>` on the server, then pulls and restarts the marketing website (`website-green`) from an image GitHub built before the approval (see **Deploy the website** below), then checks that `https://api.automaton.monster/health`, Studio, the store and the website return 200.

## One-time setup (owner)

1. Repository **Settings → Environments → New environment**, name it `production`.
2. **Required reviewers:** add `rzvdaniel`. Leave "Prevent self-review" off if you also start the runs yourself, otherwise you cannot approve your own run.
3. **Deployment branches and tags:** choose "Selected branches and tags" and add `main`.
4. **Environment secrets** (not repository secrets):
   - `PROD_SSH_HOST`: the server's host name or IP.
   - `PROD_SSH_USER`: the SSH user, which may run `sudo /usr/bin/bash /opt/automaton-server/update.sh` without a password. `update.sh` refuses `--bundle`, `--checksum`, `--install-dir`, `--config-dir`, `--backup-dir` and `--keep-backups` and `--allow-downgrade` when it runs through sudo from such an account (`SUDO_USER` set, not root, and `sudo -l` for it does not list `ALL`), so a broad rule like `update.sh *` still allows only no options and `--version`. An administrator with full sudo rights can still use them. Never add `SETENV:` or `env_keep` to this rule: the check trusts the environment sudo hands the script. Prefer the narrow rule `/usr/bin/bash /opt/automaton-server/update.sh --version server-v<X.Y.Z>` anyway (sudo-rs rejects wildcards).
   - `PROD_SSH_KEY`: a private key dedicated to this workflow, with its public key in that user's `authorized_keys`. Lock that line to the update command, so a leaked key can do nothing else:

     ```
     restrict,command="/usr/local/bin/automaton-deploy" ssh-ed25519 AAAA... deploy-production
     ```

     The first time, create `/usr/local/bin/automaton-deploy` (root-owned, mode 755) as below; after that, `update.sh` keeps it current. It accepts only the workflow's commands:

     ```bash
     #!/usr/bin/env bash
     set -euo pipefail
     [[ "${SSH_ORIGINAL_COMMAND:-}" =~ ^sudo\ /usr/bin/bash\ /opt/automaton-server/update\.sh\ --version\ server-v[0-9]+\.[0-9]+\.[0-9]+$ \
       || "${SSH_ORIGINAL_COMMAND:-}" =~ ^sudo\ /usr/local/bin/automaton-deploy-website\ [0-9a-f]{40}\ [0-9a-f]{40}\ sha256:[0-9a-f]{64}$ \
       || "${SSH_ORIGINAL_COMMAND:-}" =~ ^sudo\ /usr/local/bin/automaton-build-website\ [0-9]+\.[0-9]+\.[0-9]+$ ]] \
       || { echo "refused"; exit 1; }
     exec $SSH_ORIGINAL_COMMAND
     ```

     **The website step sets itself up.** Nothing to install by hand besides the deploy key and `/usr/local/bin/automaton-deploy` above (exactly one account must hold that key, or the sudoers line is skipped with a warning; a rewrite replaces any hand edits to the script): `update.sh` (root, from the sha256-verified release bundle, never from another download) installs, only on a host that has a `website-green` container, `/usr/local/bin/automaton-deploy-website` and `/usr/local/bin/automaton-build-website` (755), `/usr/local/lib/automaton/docker-compose.website.yml` and `docker-compose.website-build.yml` (644) and `/etc/sudoers.d/automaton-deploy-website` (440, one line per script, checked with `visudo -cf` first). The sudoers line has no argument wildcard (sudo-rs rejects it); the forced command and each script require their own plain arguments (two 40-character commits and the image digest `sha256:<64 hex>` for the pull script, an `X.Y.Z` version for the test-server build script). The sudoers user is the one account whose `authorized_keys` has the key locked to `/usr/local/bin/automaton-deploy`. If `/usr/local/bin/automaton-deploy` exists, it is rewritten atomically with the two regexes above. Re-runs change nothing that is current; a failure only warns, and the next update retries. In **Deploy production** `update.sh` runs before the website step, so the first deploy of the release that adds this sets it up and the website step works in the same run. The three-argument command (with the image digest) first reaches production with the first release cut after #2342 (after 0.2.228); the host wrapper is the one of the release being deployed, so a deploy of 0.2.228 or older, run from a newer `main`, is refused by the old wrapper before anything runs. `scripts/ci/deploy-website-over-ssh.sh` then ends the step with a warning ("the host wrapper is older than this workflow; the website was not updated"), the deploy finishes, and the release card moves to Inbox as "server deployed, website not updated" instead of Done. The first deploy of the release that contains the new wrapper installs it in `Update production` and updates the website in the same run; to update the website of an older release, deploy a release with the new wrapper first, then run **Deploy website**. Self-hosted servers are not changed.

     **Deploy the website.** The **Deploy website** workflow (`deploy-website.yml`, manual only, no push trigger) and the website step of **Deploy production** share one path. `website-image.yml` builds `docker/Dockerfile.website` on GitHub and pushes `ghcr.io/rzvdaniel/automaton-website:<main commit>-<docs commit>`. Everything comes from `main`, except `src/automaton-vue/docs`, which comes from the commit of tag `server-v<version>` (`scripts/ci/website-build-context.sh`). The build runs before the approval; the `production` environment approval comes before anything touches the server. The server then runs `sudo /usr/local/bin/automaton-deploy-website <main commit> <docs commit> sha256:<digest>`; the digest is the one the build pushed, so the image is pulled by digest and an overwritten tag cannot change what runs. The script refuses anything that is not two full commit shas that GitHub says are on `main` plus a `sha256:` digest, builds the image name itself (this repository's website package only), pulls `name@digest`, never builds, restarts only `website-green` (`--no-deps`) and never touches `/opt/automaton`. It keeps the running image's name in `/var/lib/automaton-website/previous` for rollback and returns to it on its own when the new container is not healthy; to roll back by hand run `docker pull` of the name in that file and the same compose `up` with `AUTOMATON_WEBSITE_IMAGE` set to it. Check the scripts with `bash scripts/tests/deploy-website-test.sh` and `bash scripts/tests/website-image-test.sh`.

     **One-time owner step: package visibility.** The first run creates the package `automaton-website`. Either make it public (package settings, Change visibility; the website is public anyway) or run `docker login ghcr.io` on the server as root with a read-only token (`read:packages`) so `docker pull` works. Also check the package's "Manage Actions access" lists this repository with write access.

     **Test server website (#2056).** The `upgrade-test-server` job in `server-release.yml` runs `automaton-build-website <version>` after the upgrade and checks `/catalog` returns 200, so release verification opens website pages on the test server. The host needs a `website-green` container on its own network and DNS name, and `AUTOMATON_WEBSITE_API_URL` / `AUTOMATON_WEBSITE_SITE_URL` in `/opt/automaton/.env` (its own API and site URLs; empty on production). The test server builds instead of pulling because it bakes its own URLs into the site; production never builds. Check it with `bash scripts/tests/build-website-test.sh`. The job fails if the script is missing.
   - `PROD_SSH_KNOWN_HOSTS`: the server's host key line, from `ssh-keyscan -t ed25519 <host>` checked against the real server.
5. Known limit: an agent working on your machine under your own GitHub login (not the bot) can start and approve a run as you. Only approve runs you started or asked for, and check the version and the actor on the run page.
6. Keep agent accounts without admin rights, so they cannot edit environments or secrets. Changes to the release and deploy workflows are High tier and listed as risky in the release report you read before approving a deploy.

## Run it

- **Browser:** Actions → Deploy production → Run workflow → branch `main`, version such as `0.2.103` → Run. Open the run and **Review deployments → Approve**.
- **GitHub phone app:** open the repository → Actions → Deploy production → ⋯ / Run workflow, enter the version. When the run waits, you get a notification: open it and tap **Review deployments → Approve**.

Run the version on the test server first. A failed update keeps the previous release and its recovery backup; see [Update the server](../../src/automaton-vue/docs/install.md).

## Release report and AI check

Every server release carries a report as its GitHub Release body: an AI check (Green, Yellow or Red with short reasons), a "Risky" list, and one section per merged pull request (tier, review, security pass, proof, migrations, how to revert). The **Deploy production** run summary shows the verdict and links the report before you approve the `production` environment. Red is a warning, not a block.

The AI check needs the repository secret `CLAUDE_CODE_OAUTH_TOKEN` (a Claude subscription token from `claude setup-token`). Only the release workflow reads it. Without it, or when the usage limit is hit, the body says "AI check unavailable" and the release still publishes. Render a report locally with `python3 .agents/tools/release-report.py --from server-v0.2.104 --to server-v0.2.105`.

## Publishing a server release

Run `.github/workflows/server-release.yml` on the reviewed revision with a version such as `0.1.0`. It builds and pushes the API, Worker and domain-independent Studio images to GHCR, keeps the previous infrastructure image digests, runs an isolated first-administrator smoke test, and publishes the bundle, checksum, installer and updater as `server-v0.1.0` plus a distribution image for anonymous updates. All four GHCR packages must be public (the workflow checks anonymous pulls; on first publication of the distribution package change its visibility, then rerun). Runner images are published separately by `runner-image.yml`; each server release pins the current `automaton-runner:latest` digest. The configuration tests and smoke test are development validation: accept a release on a disposable server (public DNS, certificates, clean Ubuntu with Docker) before calling it supported. The workflow tags the checked commit at the start of the run (GITHUB_TOKEN cannot create a tag at publish time once a workflow file changed on `main` meanwhile, #1959); a rerun of a failed version reuses that tag when it still points at the same commit.
