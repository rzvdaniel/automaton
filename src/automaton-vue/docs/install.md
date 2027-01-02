---
title: Install Automaton
description: Let your AI install Automaton on your server, or follow every step yourself.
order: 6
---

# Install Automaton

Your AI can install Automaton for you. You do only the parts that need a person: rent a server, point your domain at it, and choose your password.

<AudienceTabs>
<template v-slot:human>

## Set it up with your AI

You need an AI that can run commands on your computer, such as [Claude Code](https://claude.com/claude-code).

1. **Rent a server.** Any provider works. Choose Ubuntu 24.04, x86_64, with 4 GB of memory, and make sure you can sign in to it over SSH.
2. **Have a domain.** At your domain provider, add A records for `api`, `studio`, `store`, `apps` and `*.apps` that point at the server's address. Turn any proxy off ("DNS only"). Not sure how? Ask your AI to explain it for your provider.
3. **Give this to your AI**, with your own server, domain and email:

   ```text
   Install Automaton on my server root@203.0.113.10 for the domain example.com.
   Use you@example.com for the certificates and for the administrator.
   Follow https://automaton.monster/docs/install, section "For AI agents".
   When you finish, give me the link to choose my password.
   ```

4. **Open the link and choose your password.** Only you see it. The link works once, for 30 minutes; if it ran out, ask your AI for a new one.
5. **Save your backup key.** Studio shows it after you sign in. Put it in a password manager: without it, a backup cannot be restored.

That's all. Your server is ready, and your AI can go on from there: [build an app](./work-with-ai), install one from the catalog, or help you with the [first steps](./first-steps).

## Who does what later

| Your AI can | You do |
|---|---|
| Build, deploy, share and fix apps | Choose passwords and turn on two-factor |
| Install apps from the catalog | Save the backup key |
| Read logs and find what went wrong | Approve what an app may do |
| Update the server and its Runners | Say yes before a restore or before anything is deleted |

Backups run every night and certificates renew by themselves. You can also do everyday work yourself in Studio: for example, **Server → Update Automaton** updates the server. See [A tour of Studio](./studio-tour).

Want to type the commands yourself? The **For your AI** tab has every step.

</template>
<template v-slot:ai>

## Install step by step

From a fresh server to a Runner that shows as connected in Studio, in about ten minutes. People can follow the same steps by hand.

> **AI agent? Read this first.** Never print, paste or store a password, the setup token (`/etc/automaton/secrets/setup-token`) or the backup key in your messages. Install with the command in [For AI agents](#for-ai-agents), not the one in step 2: with `--admin-email` nobody knows the administrator's password, so you could not sign in the CLI. Finish with `automaton server password-link --email "$EMAIL"` (prefix `sudo` as non-root) and give the user only that link: it works once for 30 minutes, and each new link voids the earlier ones. Tell the user that Studio shows their backup key after they sign in and that they must save it in a password manager.

## You need

- One x86_64 Linux server (Ubuntu 22.04, 24.04, 26.04 or Debian 12) with at least 2 GB of RAM, 10 GiB of free disk, `sudo` and internet access.
- A domain whose DNS you can edit, and an email address for certificate notices.
- Ports 80, 443 and 5671 open to the internet.
- `curl`, `python3` and `jq`. On a fresh server: `sudo apt-get install -y curl python3 jq`.

## 1. Point your domain at the server

Create these A records (or AAAA) for the server's public IP, set to **DNS only** (no proxy), with your own domain: `api.example.com`, `studio.example.com`, `store.example.com` (redirects to your Front Keeper storefront once you install it, otherwise shows how), `apps.example.com` and `*.apps.example.com`. The installer checks exactly these names; the bare `example.com` is not needed. If you use Cloudflare or delegated certificates for published apps, the installer prints one more record for `_acme-challenge.apps`.

## 2. Install the server

```bash
curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/scripts/install-automaton.sh -o install-automaton.sh
less install-automaton.sh
sudo bash install-automaton.sh --domain example.com --email you@example.com --admin-email you@example.com
```

The installer checks DNS first and tells you which names to fix. It installs Docker if needed and starts the server. Without `--admin-email` it asks for the administrator email (the address you sign in with; not the certificate email). It then creates that administrator with a password nobody sees, writes a one-time link where you choose your own to the root-only file `/root/automaton-admin-link.txt` (read it with `sudo cat`), and connects a Runner named `main` on this server, so steps 3 and 5 are already done when it finishes. Add `--no-runner` to skip all of that (steps 3 and 5 then apply), or `--quiet` to keep the setup link out of the terminal and skip the question (read the token in step 3). If the Runner cannot connect, the install still succeeds and prints the command to run by hand (step 5). The installer never prints the backup key: after the first administrator signs in, Studio shows it once on a **Save your backup key** step. Save it in a password manager, then paste it back into the page; only when it matches the server's backup key does the server delete its copy (a wrong paste says "This is not the backup key" and keeps it). If you skip the step, the key stays in the root-only file `/etc/automaton/secrets/backup-key` and the Backups page keeps warning.

Check it:

```bash
curl -fsS https://api.example.com/health
```

You should see `"status":"ok"`.

## 3. Create the first administrator

Skip this step if you gave the installer an administrator email in step 2 (and did not use `--no-runner`).

Run this on the server in Bash. It asks for your email and a password at a hidden prompt (12 or more characters with upper and lower case, a number and a symbol). The email you type is your sign-in; it is not the certificate email.

```bash
API=https://api.example.com
read -rp "Administrator email: " EMAIL
read -rsp "Password: " PASSWORD; echo
jq -n --arg name "Administrator" --arg email "$EMAIL" --arg password "$PASSWORD" \
   '{name: $name, email: $email, password: $password}' |
  curl -s -w '\nHTTP %{http_code}\n' -X POST "$API/api/install" \
    -H @<(printf 'X-Automaton-Setup-Token: %s\n' "$(sudo cat /etc/automaton/secrets/setup-token)") \
    -H 'Content-Type: application/json' --data-binary @-
```

The last line must say `HTTP 200`. Then run `unset PASSWORD`.

## 4. Sign in the CLI

```bash
curl -fsSL https://github.com/rzvdaniel/automaton/releases/latest/download/install.sh | sh
export PATH="$HOME/.local/bin:$PATH"
automaton login --device --server "$API"
```

Open the address it prints in a browser, sign in with the administrator account and approve. `automaton whoami` should name your server. Other ways to sign in: [CLI login](./cli#log-in-without-a-browser).

## 5. Add a Runner

A Runner is the service that builds and runs your apps. The installer in step 2 already connected one named `main` unless you used `--no-runner`; check with `automaton runners`. To install one on the server yourself:

```bash
automaton runners install --name main --local --yes
```

It waits up to five minutes and prints the Runner ID when it connects. Another machine: `automaton runners install --name NAME --ssh user@host --yes`. No sudo there: use `--print-command` and run the printed command on that host before `--timeout` (300 seconds) ends. On a Windows PC, use **Runners → Install Machine Management Runner** in Studio and follow it.

## 6. See it in Studio

```bash
automaton runners
```

`main` should be `connected`. Open `https://studio.example.com`, sign in and open **Runners**: `main` shows as online. You are done. Next: [First steps](./first-steps) (save the backup key, turn on two-factor, set up [email](./email), invite people).

## Update the server and Runners

You must be a system administrator.

```bash
automaton server update --wait --runners
```

It installs the latest release (pin one with `--version server-vX.Y.Z`). A release that changes Traefik, RabbitMQ, PostgreSQL or the certificate responder is first a GitHub pre-release: installs and update checks skip it until it is published, but `--version` still installs it, checks `/health` and prints the version. `--runners` also upgrades Runners on an old image; a server update alone leaves them as they are. `automaton runners upgrade main --wait` upgrades one. Apps stay open while a Runner is upgraded, also on other machines; the first upgrade from a version older than 0.2.285 still has a short gap there. During a server update the new API starts next to the old one, so Studio, the store and apps keep answering. This needs 600 MB of free memory and 0.2.287 or newer, or 0.2.290 or newer if apps run on other machines. Otherwise, when the release also patches PostgreSQL or RabbitMQ (normally at most once a month), or when a release cannot run next to the installed one, the update replaces the API and prints the reason: private apps, the store and the data in Studio then wait about 15 seconds, while Studio's pages and public apps on the main server stay open. To always replace the API, set `API_SIDE_BY_SIDE=false` in `/opt/automaton-server/.env`. Check the last run with `automaton server update-status`. In Studio: **Server → Update Automaton**. Over SSH: `sudo bash /opt/automaton-server/update.sh`. A failed update leaves the old release running and names the failing step; the log is `/var/lib/automaton/update/status/update.log`. Remove a Runner with `automaton runners delete main --ssh user@host` after you delete or move its apps.

### What an update covers

An update brings Automaton, and the newest patch of Traefik 3, PostgreSQL 16, RabbitMQ and the certificate responder image that is at least 7 days old. The release notes name the services an update restarts (the database, RabbitMQ or Traefik, which is a short outage), so you can choose the moment. The updater pulls the new images before it changes anything; if the update fails, it returns these services to their old images. It refuses a new major version of PostgreSQL or RabbitMQ.

It does not cover the operating system, Docker, backups you keep elsewhere, or changes you made yourself.

## Create the server with Automaton already on it

Instead of SSH, paste this into the **User data** (cloud-init) box when you create the server. Add the DNS records from step 1 first, or add them within 30 minutes: the installer keeps checking. Hetzner Cloud: **Create server → Cloud config**. DigitalOcean: **Create Droplet → Advanced options → Add initialization scripts (free)**. Use an Ubuntu 24.04 x86_64 server.

```yaml
#cloud-config
runcmd:
  - curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/scripts/install-automaton.sh -o /root/install-automaton.sh
  - bash /root/install-automaton.sh --unattended --domain example.com --email you@example.com --admin-email you@example.com
```

Change the three addresses. A few minutes after boot, `https://api.example.com/health` answers `ok`. The administrator is created with a password nobody sees, and a one-time link to choose your own is written to the root-only file `/root/automaton-admin-link.txt` (valid 30 minutes; the file says how to make a new one). Read it over SSH with `sudo cat /root/automaton-admin-link.txt`. The log is `/var/log/automaton-install.log`; no password, token or key is written to it or to `/var/log/cloud-init-output.log`. After you set the password and sign in, Studio shows the backup key on a **Save your backup key** step; pasting the key back there deletes the server's copy once it matches. The installer also connects a Runner named `main` on the same server, so Studio shows it connected when you sign in; add `--no-runner` to skip it (for a server that only hosts the control plane). If it cannot connect, the log says so and step 5 above does it by hand. Options: `--no-runner`, `--dns-wait-minutes N` (default 30), `--tls-mode`, `--public-ip`.

## Use your own certificate

If Let's Encrypt is not allowed on your network, install with a certificate you already have, such as a company wildcard:

```bash
sudo bash install-automaton.sh --domain example.com --email admin@example.com \
  --tls-mode custom --cert-file /path/fullchain.pem --key-file /path/privkey.pem
```

The certificate (PEM, with its chain) must cover `api`, `studio`, `store` and `apps` under your domain and `*.apps.example.com`, for example `*.example.com` plus `*.apps.example.com`. The installer checks this, names any missing name and changes nothing if the key does not belong to the certificate. No certificate is requested from anyone; published apps use the same certificate, and a custom domain on an app needs a certificate of its own.

To renew, put the new files in place and run `sudo python3 /opt/automaton-server/configure.py --config-dir /etc/automaton --replace-certificate --cert-file NEW.pem --key-file NEW.key`. Traefik loads it within seconds. Switching an existing server to or from custom certificates is not supported yet.

## Common errors

- **DNS check fails.** Fix the records the installer lists, wait, rerun the same command. Proxied (orange cloud) records break certificates.
- **`automaton: command not found`.** Run `export PATH="$HOME/.local/bin:$PATH"`.
- **Certificate not issued.** Port 80 must be reachable. A Let's Encrypt `429 rateLimited` means the host names used their weekly limit (five certificates in seven days): wait for the retry time it prints, then rerun the same command.
- **Port in use or another installation found.** The installer refuses to take over; free the port or use a clean server.
- **Retrying.** Rerun the same command with the same domain and email; generated credentials are kept. Never run `docker compose down -v`: it deletes data.

## Uninstall

```bash
curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/scripts/uninstall-automaton.sh -o uninstall-automaton.sh
sudo bash uninstall-automaton.sh --dry-run      # list what would go
sudo bash uninstall-automaton.sh                # remove, keep data
sudo bash uninstall-automaton.sh --delete-data --confirm example.com   # also delete data, after a final backup
```

Docker stays. Without `--delete-data` your volumes, backups and backup key are kept, and a fresh install refuses to run over them.

## For AI agents

The rules in **AI agent? Read this first**, at the start of [Install step by step](#install-step-by-step), apply to every step. Ask the user only for what they alone can give: root SSH access, the domain (DNS-only A records for `api.`, `studio.`, `store.` and `apps.` plus `*.apps.` under the domain), the certificate email and the administrator's email. Run every step in one root shell. Install `jq curl python3 libicu-dev` first and check `jq --version`. Then install the server:

```bash
curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/scripts/install-automaton.sh -o install-automaton.sh
bash install-automaton.sh --quiet --domain example.com --email you@example.com
```

Leave `--admin-email` out: you create the administrator yourself in the next step. With `--quiet` the setup link is not printed and the backup key stays in `/etc/automaton/secrets/backup-key` (root-only, mode 0600) instead of the output.

Install the CLI with the first two lines of [step 4](#4-sign-in-the-cli).

**If the administrator already exists** (you did use `--admin-email`, or someone finished the setup), do not set a password yourself and skip the password steps below. If nobody knows the password yet, run `automaton server password-link --email "$EMAIL"`, give the user that link and wait until they have chosen one. Then sign in the CLI with `automaton login --device --server https://api.DOMAIN`: the user opens the address it prints and approves within 10 minutes; if it ran out, run it again.

Otherwise create the administrator with a password the agent generates and keeps only in a shell variable, then `unset`:

```bash
PASSWORD=$(printf 'Aa1!'; openssl rand -base64 24 | tr -d '\n=')
```

Post it as in step 3 (reading the token with `cat`); the answer must end with `HTTP 200`. Sign the CLI in without a browser: write the password to a root-only file and run `automaton login --server https://api.DOMAIN --email "$EMAIL" < password-file` (it reads the password from standard input and saves a developer key). For MCP, create a key into a root-only file with `automaton keys create --name mcp --email "$EMAIL" --out mcp-key < password-file` and pass it to your MCP client from that file; never print it or put it in a message. Add the Runner, build any requested app, and last run `automaton server password-link --email "$EMAIL"` (prefix `sudo` as non-root). Show only the printed link in the final message: it works once for 30 minutes and lets the user set their own password, and each new link voids the earlier ones. The password, the MCP key and the backup key never appear in it. Last, tell the user that Studio shows the backup key after they sign in and ask them to save it in a password manager.

## Move a MySQL server to PostgreSQL

Servers installed before PostgreSQL (`release.env` has a `MYSQL_IMAGE` line) keep their data in MySQL until `migrate-to-postgresql.sh` copies and verifies every table and switches over. The MySQL volume is never modified. Before you start: 10 GiB free, a running server, an administrator account in `AUTOMATON_CHECK_EMAIL` / `AUTOMATON_CHECK_PASSWORD`, a provider snapshot, `tmux` or `screen`, and a quiet moment: API and Worker are down while data is copied (apps keep running). Rehearse on a restored backup on a scratch machine first (`--rehearsal`).

```bash
curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/docker/install/migrate-to-postgresql.sh -o migrate-to-postgresql.sh
less migrate-to-postgresql.sh
sudo bash migrate-to-postgresql.sh --version server-vX.Y.Z                         # report only
sudo -E bash migrate-to-postgresql.sh --version server-vX.Y.Z --run --confirm your-domain.example
```

The report lists work in flight; wait for it or pass `--discard-in-flight`. The run takes a recovery backup (`backups/mysql-to-postgresql-<time>`), copies everything in one transaction, verifies counts, hashes, foreign keys and sequences, and starts the new API and Worker. If it stops before the switch it returns to MySQL by itself (otherwise fix the problem and run `--rollback`, safe to repeat). After the switch, run `--finish` with the same release and `AUTOMATON_CHECK_*` set. To go back: `sudo bash /opt/automaton-server/migrate-to-postgresql.sh --rollback --confirm your-domain.example` (anything written to PostgreSQL after the switch is lost). An adopted installation needs a rehearsal first. Afterwards sign in, open an app and run an Action that reads a secret.

</template>
</AudienceTabs>

## Next

- Secure the server and add people: [First steps](./first-steps).
- Build your first app: [Work with AI](./work-with-ai).
- Something failed: [When something goes wrong](./when-something-goes-wrong).
- Reference: [Back up and restore](./backup-restore) and [Security overview](./security). Found a security problem? Report it privately through the [security policy](https://github.com/rzvdaniel/automaton/security/policy).
