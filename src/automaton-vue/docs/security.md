---
title: Security overview
description: How an Automaton installation isolates apps, protects secrets and app permissions, audits changes, and what is out of scope.
order: 160
---

# Security overview

How an Automaton installation protects apps, secrets and administrator control today. This page describes current behaviour, not plans. To report a problem, see [SECURITY.md](https://github.com/rzvdaniel/automaton/blob/main/SECURITY.md).

## Who runs what

- **Your server** runs the API, Worker and Studio in containers behind Traefik with HTTPS. You install and update it; the Automaton project hosts nothing for you.
- **Self sign-up is disabled.** Accounts are created or invited by an administrator.
- **Runners** are trusted management services, one per machine. A Runner connects to the server's message broker over TLS (port 5671) with its own credential and receives work only for the deployment targets assigned to it. Its API key works only for the Runner itself: it cannot read or change its owner's apps or other Runners.
- **App gateways** carry visits to the apps of one machine. A gateway has a key of its own that only opens the connection for this traffic: it cannot deploy, read secrets, run Actions or act as the Runner. Someone who stole it could receive the visits to that machine's apps, so the server keeps only its hash and the Runner stores it readable by itself alone.

## How apps are isolated

User code does not run inside the Runner process. APIs, server-rendered sites, Actions and builds run in separate Docker containers that the Runner creates with:

- all Linux capabilities dropped and `no-new-privileges`;
- the CPU, memory and process limits the server configures;
- the deployed app files mounted read-only, plus a per-app data directory for persistent data;
- for Actions and builds, a non-root user; Actions also get a read-only root filesystem.

Generic deployments do not accept host mounts, privileged containers, host networking or the Docker socket. Static sites share one Nginx serving container that serves each app's published files.

An app with its own container runs on its own small Docker network, which only the Runner and its app gateway join to proxy requests, so such apps cannot reach each other directly. Actions run on their app's network too. After an update, the Runner moves the apps that still run on Docker's shared network, and the static-site container, to their own networks, one at a time: the old container keeps serving until the new one is healthy (an app with `update: stop-first`, or a Compose app that keeps data in volumes, is away for a moment). A Compose app keeps the images it runs. A paused app moves when you resume it. An app that cannot be moved keeps running on the shared network, where other apps there can reach it; Home and `automaton apps` give the reason (for the static-site container, the Runner log does), and the Runner tries again when it restarts. App networks do not limit what an app reaches on the internet or on the machine itself. If they break something, an administrator can turn them off on the server with `docker exec <Runner container> touch /app/config/app-networks-off` and deploy the app again. This switch goes away in a later release.

An app never sees another app's data, with one exception the people who manage both apps choose. A data grant lets an admin tool (a database admin, a file browser) open a named data volume of another app that runs on the same Runner. It is read-only unless you confirm read-write a second time, shows on both apps (`GET /api/apps/{id}/data-grants`), is logged in Activity and the audit log, restarts the receiving app so it takes effect, and stops working as soon as you remove it. Add one with `POST /api/apps/{source-id}/data-grants` (`granteeAppId`, `volume`, and `readWrite` plus `confirmReadWrite` for write access) and remove it with `DELETE /api/apps/{id}/data-grants/{grant-id}`. The volume appears in the receiving app's container under `/granted/<app>/<volume>`.

One app can use another only through a connection that the people of the other app approve; for an offer marked sensitive, and for an app that holds server permissions or other apps' data, a system administrator. The API checks every request against the approved methods and paths, tells the other app who asks, and passes on no cookie, person or token. Removing the connection stops it at once. The paths and queries of these requests are in no log (in the proxy's log only with a Traefik older than 3.4.1). See [Use another app](./build-an-app#use-another-app).

The app's page in Studio has a read-only **Files** tab for the people who manage the app: a folder-first list with sizes, text files up to 1 MB shown as plain text, and a download for any file (`GET /api/apps/{id}/files?path=` and `GET /api/apps/{id}/files/content?path=`). The Runner reads the volume through a throwaway container with no network, and a path or link that leaves the volume is refused. An administrator who does not manage the app sees the tab only while an app they manage holds a data grant on that volume; every list, view and download by such an administrator appears in Activity and the audit log with the path, never the content. Anyone else gets 404.

Containers are a process boundary, not a virtual machine. On a shared machine they suit people who trust each other (one person, a team, an organisation), not mutually untrusted tenants. Put workloads you do not trust on a separate machine with its own Runner.

## Runners and the docker socket

A Machine Management Runner has access to the host's Docker socket to manage bounded app and Action containers, so a compromised Runner could control host Docker. Install it only on machines you trust, keep user code in the isolated containers above, and keep a Runner's enrollment command private: it is a one-time secret, returned once and stored by the API as a hash.

## Secrets

- App, project and personal secrets are stored encrypted on the server (ASP.NET Core Data Protection).
- Values are write-only: Studio, the API and the CLI never return a value after it is saved. `automaton secrets set` reads the value from standard input so it stays out of shell history and AI chat.
- Secrets reach an app's Actions and runtime containers as environment variables. A Runner fetches them with its own credential, only for targets assigned to it. Secret values are redacted from Action logs and results.
- Static sites cannot use secrets, because everything they ship reaches the browser.

## How long a sign-in lasts

Studio signs you out after 4 days without use. A private app you open stays signed in as long as Studio does, also in its own tab; signing out of Studio in that browser, a password reset or removing the share ends it within seconds. Changing your password signs you out everywhere. Disabling a person ends their sign-ins, keys and webhooks at once; their apps, schedules and Runners keep running.

## Two-factor sign-in

While two-factor is off, Home shows a banner that suggests it. **Set up** opens that section; **Dismiss** hides the banner in this browser for that person. A system administrator sees it instead as a step of the setup guide on Home, which stays until two-factor is on.

Each person can turn on two-factor sign-in under **Settings → Account → Two-factor**. Scan the QR code with an authenticator app (or type the key), enter the first code, and save the ten recovery codes shown once (click the card to copy them all, or press **Download**); tick **I saved them** to finish. After that, sign-in asks for a code after the password. The code box is already focused, and typing or pasting six digits submits them without a click (also when turning two-factor on); recovery codes, turning it off and new recovery codes use the button. **Use a recovery code** switches the field; each recovery code works once. After several wrong codes the screen asks you to wait a moment, and a recovery code still works. Turning two-factor off or getting new recovery codes asks for a current code. If both the phone and the codes are lost, see [I lost my phone and my recovery codes](when-something-goes-wrong.md#i-lost-my-phone-and-my-recovery-codes).

## Company sign-in

Company sign-in lets people sign in with their Microsoft or Google work account. It is off until a system administrator sets it up under **Settings → Company sign-in**. It never creates accounts: an administrator still invites each person, and the person signs in with the work account that has the same email address.

Setup is similar for both providers. The settings page shows two redirect addresses on your API address: one for sign-in and one for the test. Register both with the provider, enter the values in Studio, and press **Test**; the settings only start working once a real sign-in at the provider has passed.

### Microsoft

1. In the Microsoft Entra admin center open **App registrations → New registration**. Choose **Accounts in this organizational directory only**.
2. Under **Authentication** add a **Web** platform with the two redirect addresses from the settings page.
3. Under **Token configuration** add optional claims for the **ID** token: `email`, `xms_edov` and `acct`. Microsoft needs them: `email` and `xms_edov` prove the address is verified, `acct` lets Automaton refuse guests.
4. Under **Certificates & secrets** create a client secret.
5. In Studio choose Microsoft and enter the directory (tenant) ID, the application (client) ID and the secret.

### Google

Follow the [step-by-step guide for company sign-in with Google](company-sign-in.md).

### What it does and does not cover

- Automaton two-factor still applies after company sign-in. The provider's own multi-factor check is not counted.
- System administrators always keep password sign-in, so a broken provider never locks the server out.
- API keys do not pass through the provider. They stop when an administrator disables the account in Automaton, not when only the company account is disabled.
- If the provider is down, people already signed in stay signed in for a limited time and the password form keeps working where it is allowed.

To switch it off from the server, see [Company sign-in is broken](when-something-goes-wrong.md#company-sign-in-is-broken).

## App permissions

An app that needs platform access declares permissions in `automaton.json` (for example `backups:read` the read-only `server:read` and `security:read` (fail2ban bans, no firewall access), `security:manage` (unban or allowlist an address for a system administrator; approve only for an app that administrators alone can open), `server:cleanup` (read the nightly cleanup and change or run it; approve only for an app that administrators alone can open), or `notify:email`, which only emails the server's own users and an administrator-managed allowed list). Nothing is granted until a system administrator approves the request in Studio; the platform then issues a scoped key and stores it as an app secret. The API rejects calls outside the approved permissions, and revoking the approval stops the next call.

## Audit log

Secret changes and uses (names, scopes and versions, never values) are recorded in the platform audit log and kept for 180 days; app permission requests, approvals and revocations are recorded there too. App owners see their app's history under **Secrets → Show history**; administrators see all events under **Admin → Audit Events**. Every audit event is also written to the API server logs, successful ones at Information level and failed or denied ones at Warning, with property `category=Audit` (never secret values). Find them in the API log files with `grep Audit diagnostic-*.log`, or in VictoriaLogs with `category:Audit`. The API, Worker and Runner logs show `[email]` instead of email addresses, leave out the last part of public IP addresses (`203.0.113.x`), and name the person by account id; **Admin → Audit Events** has the name and the full address. The web server's access log keeps full IP addresses, because fail2ban blocks attackers with them.

## SSH and the firewall

At the end of an install the installer checks how the VPS is set up: SSH password login, root login with a password, ports other than 22, 80, 443 and 5671 (Runners) open to the internet, and whether a firewall is on. It prints what it found and, when you run it in a terminal, asks before each fix, for example "SSH allows passwords. Turn it off? [Y/n]". Turning passwords off is written to `/etc/ssh/sshd_config.d/00-automaton-hardening.conf` (delete that file to allow passwords again) and is refused when no account has an authorized SSH key, so you cannot lock yourself out. The firewall fix turns on `ufw` with those ports and the port sshd listens on. With `--unattended` or `--quiet` the installer only warns and changes nothing. Run the check again any time: `sudo python3 /opt/automaton-server/host_security.py`.

Server Keeper shows the same findings as a "needs you" item once the Runner has measured them (a few minutes). It cannot change them. Cloud provider firewalls are not checked, and Server Keeper cannot see `iptables` or `nftables` rules, so it does not report a missing firewall; the installer does.

## Security headers

Studio, the API, `store.<domain>` and the apps address send `Strict-Transport-Security` (one year, subdomains included) and `X-Content-Type-Options: nosniff`. Studio and the store also forbid being framed and send a Content-Security-Policy. The API, and the gateway for apps, add what a response lacks, so it works the same after an upgrade: `nosniff` always, and for API data responses `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'` plus `X-Frame-Options: DENY`; an app's page without its own policy gets `frame-ancestors` allowing only itself and Studio. The Content-Security-Policy and frame rules the API and apps set themselves are kept. nginx does not reveal its version. The installer and updates add the headers to installations it configured; a hand-edited `dynamic/installation.yml` is left as it is, but an update prints a warning naming each router that has no header middleware; add `security-headers@file` (Studio) or `app-security-headers@file` to those routers yourself. Apps' own responses keep the headers the apps set; an app without its own `Strict-Transport-Security` gets 30 days, without subdomains.

## Scanners and password guessing

The installer and every update set up [fail2ban](https://github.com/fail2ban/fail2ban) with three jails: `sshd`, `automaton-scanner` (20 requests for junk paths such as `/.env`, `/wp-admin` or `*credentials*` that answer 404, or 404 bursts on Studio, the API root and the store, within a minute) and `automaton-signin` (10 failed Automaton sign-ins or rejected API keys within ten minutes). A banned address is blocked at the firewall (Docker's `DOCKER-USER` chain, so ports 80, 443 and 5671 are really closed to it) for an hour, longer each time it returns. Real traffic is never limited: pages, published apps' links, Studio's live connection and uploads do not count. The jails read Traefik's access log (it keeps no request headers), kept in the certificates volume and rotated daily. An update adds the `accessLog` block to a YAML `traefik.yml` that lacks it; if it cannot do that safely, the host security check reports "Web attackers are never banned" and shows the block to add.

New passwords need at least 12 characters with upper and lower case, a number and a symbol, and easy ones such as `Password123!` are refused. Only an administrator can change the email address of an account.

The API also limits attempts per client address (the address Traefik forwards), and answers `429 Too Many Requests` past the limit. Defaults: sign-in 5 a minute; password reset request 5 an hour; password reset 5 an hour; accepting a team invitation 10 per ten minutes; approving a CLI or AI sign-in 10 per ten minutes; rejected API keys 10 a minute (after that a request carrying an API key gets 429 until the minute is over, except one with a key the API accepted in the last few minutes, so a Runner on the same address keeps working). Change them in `appsettings.Production.json` under `RateLimiting`, for example `"AuthForgotPassword": { "PermitLimit": 5, "WindowSeconds": 3600 }` (names: `AuthLogin`, `AuthForgotPassword`, `AuthResetPassword`, `InvitationAccept`, `CliApproval`, `ApiKeyFailures`). Normal signed-in traffic is not affected. A rejected API key carries an `X-Automaton-Auth-Failure` response header, which Traefik's access log keeps so `automaton-signin` can ban the address.

To never ban an address, for example an office behind one shared IP, create `/etc/fail2ban/jail.local` if it does not exist and add a `[DEFAULT]` section with your address, keeping the loopback ones: `[DEFAULT]` then `ignoreip = 127.0.0.1/8 ::1 203.0.113.7` (space-separated, one line; `sshd` and the Automaton jails extend it, so the reload is enough). Run `sudo fail2ban-client reload`; `sudo fail2ban-client status` lists all jails. The installer and updates also add the address you run them from in an SSH terminal session to the `sshd` jail's allowlist, so failed logins before the install (a wrong key) cannot lock you out; this works only when the session has a terminal and a real IPv4 or IPv6 address, otherwise allowlist your address yourself. Those addresses stay until you remove them from the `# admin-ssh-ip:` line in `/etc/fail2ban/jail.d/automaton.conf` (then run `fail2ban.sh` again). List bans with `sudo fail2ban-client status automaton-scanner` (or `sshd`, `automaton-signin`) and lift one with `sudo fail2ban-client unban <address>` (for SSH: `sudo fail2ban-client set sshd unbanip <address>`).

Behind a proxy or load balancer, Traefik sees the proxy's address, so allowlist the proxy or turn the Automaton jails off (`enabled = false` in a `jail.local` section for each of them).

## How security is tested

These are the project's own automated checks, not an independent audit. The workflows and their results are public.

| When | What is checked |
|---|---|
| Every change | [Tests](https://github.com/rzvdaniel/automaton/actions/workflows/tests.yml), including who may call which address, and a check for libraries with known vulnerabilities. The change is reviewed separately from its author, mostly by AI reviewers, with a second security review for sign-in, secrets and permissions. |
| Continuously | GitHub looks for leaked secrets and unsafe code (CodeQL). |
| Every night | [Known vulnerabilities](https://github.com/rzvdaniel/automaton/actions/workflows/dependency-audit.yml) in the libraries in use. |
| Every release | [Installed on a new server](https://github.com/rzvdaniel/automaton/actions/workflows/release-install-check.yml) and checked. |
| Every week | [An attack scan with OWASP ZAP](https://github.com/rzvdaniel/automaton/actions/workflows/security-full-scan.yml), with an administrator's API key, against the newest release on a throwaway server. Pages that need a personal sign-in are only tried from outside. |
| Every month | [A real backup is restored](https://github.com/rzvdaniel/automaton/actions/workflows/restore-drill.yml) onto a new server. |

Found a problem? [Report it privately](https://github.com/rzvdaniel/automaton/security/advisories/new).

## Out of scope

- Public multi-tenant hosting: letting strangers run code on a shared machine.
- Protection against someone with root on your server or Runner machines, or with an administrator account.
- Your hosting provider, DNS and domain, and the apps you deploy (their code, dependencies and authentication).
- Off-server backups: nightly backups stay on the server; copies elsewhere are yours to arrange (see [backups and restore](./backup-restore)).
