---
title: Back up and restore
description: Nightly server backups, how to take and list one, and how to restore the database and keys from a backup.
order: 100
---

# Back up and restore

This page covers the server's database and keys and the data of the apps this server's host runs. It does not cover data an app keeps outside the server, or apps on other Runner hosts.

## What to ask the user

Taking or listing a backup needs no input. Ask before a restore (it replaces the database, configuration and keys) and for the backup to restore. Never ask for or print the backup's encryption password or keys; keep archives off the chat.

## Prerequisites

SSH access with sudo on the server for the `sudo` commands below; they run on the server host, while the `automaton` commands run from your own machine, signed in to the server. Without sudo, use Studio's **Backups** page or `automaton server backup` and `automaton server backup-status` (they show times, not the folder name; the folder name `automaton-YYYYMMDDTHHMMSSZ` is listed by `backup.sh --list` or Studio's **Backups** page).

## What you get by default

The installer turns on a nightly backup that starts within the hour after 03:00 UTC and keeps the newest 7 in `/opt/automaton-server/backups/nightly`. Each holds a PostgreSQL dump and the keys that decrypt it. The **Backups** page in Studio shows the last backup, the next one, the off-site copy and the backup key on its Overview tab, with every machine below (machines with problems first; open one to see its apps; "off-site" shows only for a copy that reached the current storage) and a warning while no off-site storage is set. Its History tab lists the latest 14 backups with their restore commands, and its Storage tab sets the nightly time, how many backups are kept and the off-site storage. It also has a **Back up now** button for administrators (CLI: `automaton server backup`, and `automaton server backup-status` for the next scheduled run; right after a backup it can show the old time for about 25 s).

The number kept (at least 3, default 7) and the nightly time (UTC, default 03:00) are saved in `/etc/automaton/backup-settings` (`keep=14` and `time=01:00` lines) and survive updates. A system administrator can change them on the Backups page's Storage tab, which asks the server through a request file that the root unit `automaton-backup-settings.path` validates and applies; on the server, edit the file and run `sudo bash /opt/automaton-server/backup.sh --install-timer`. Lowering the number removes the older backups at the next backup. Safety backups (taken before a restore, marked by a `safety` file in the folder) do not count toward this number; only the newest 3 are kept.

Each backup folder holds `database.dump` (custom-format `pg_dump`), the API and Worker Data Protection keys, the server version and checksums, plus an encrypted `.tar.age` archive. Archives are encrypted to the public key in `/etc/automaton/backup-recipient`. Studio shows the matching private key to the first system administrator after they sign in, and the server deletes its copy once they paste it back and it matches (until then it stays in `/etc/automaton/secrets/backup-key` and Studio warns): save it in a password manager at once, an archive cannot be restored without it, and someone who breaks into the server cannot decrypt your off-site copies. Studio's **Backups** page says whether the key is kept off the server. Administrators can also start a backup from Studio or the CLI; the API never runs it as root (a systemd path unit `automaton-backup-request.path` runs it).

**Restore check.** From the CLI, an administrator runs `automaton server restore-check` for the status, `automaton server restore-check set --off` or `set --on --schedule weekly` (`daily`, `weekly` or `monthly`) to change it, and `automaton server restore-check run` to ask for a check now. `restore-check.sh` (weekly by default) restores the latest backup into a throwaway database and records the result in `status/backup.json`. The API reports it at `GET /api/Install/backups/restore-check` (setting, schedule `daily`, `weekly` or `monthly`, the latest result and up to 90 earlier ones), changes it with `PUT` (`{"enabled": false, "schedule": "weekly"}`) and asks for a run with `POST .../run`. System administrators can do all three; so can an app that holds the approved `backups:check` permission, which grants nothing else (`backups:read` does not reach it). The host applies a change through `automaton-restore-check-settings.path` (installed by `restore-check.sh --install-timer`) and runs a requested check through `automaton-restore-check-request.path`; a second request while one is pending is refused. The **Backups** page in Studio shows the state in words (not yet proven, proven, failed, skipped or off), the schedule and next run, a switch, a schedule picker, **Check now**, the last 90 checks and a line on what stays yours to keep (your backup key, your bucket account, a plan for a replacement server). A failed check, or one that has never run while the setting is on, shows as a card on Home, and a failure also reaches system administrators' bell; switching the check off removes both.

**Nightly cleanup** runs in the Runner at 05:00 UTC by default: it removes unused Docker images and build cache older than 7 days and trims journal files above 200 MB, never volumes, images of existing containers or backups. Administrators see and change it on Studio's **Server** page.

## App data in the backup

The server's own backup (`backup.sh`) holds the database, the keys and checksums, not app data. Each Runner backs up its apps with restic (see Backup storage below), so one method covers web apps, Actions and Compose volumes, and the Backups page shows those results. Backups taken before this change still contain `app-data` archives and still restore.

Not included in the server backup: data an app keeps outside the server, `/etc/automaton`, and the server's own volumes other than the database (the keys are included separately). Keep copies off the machine they protect and test a restore on an isolated replacement.

## Backup storage on the server

An administrator sets the object storage (R2, S3 or Hetzner Object Storage: https endpoint, bucket, region, access key, secret key and how many backups to keep) once with `PUT /api/admin/installation/backup-storage`. The secret key and the repository password the server generates for each Runner are stored encrypted in the server database, so the server backup carries them, and no response or log shows them. After each host backup (the nightly one or Back up now) the server asks every online Runner to back up its apps with its own password, and sends the storage access only to Runners owned by a system administrator or allowed by one (`PUT /api/admin/installation/backup-storage/runners/<id>/allowed` with `true` or `false`); other Runners back up locally and their result says so, records each Runner's result (`GET /api/admin/installation/backup-storage/results`), and sends the server's own encrypted archive to the same bucket under a folder unique to this server (`server-<id>/`, so two servers sharing a bucket never prune each other's archives), keeping the newest ones. All machines share this one storage key, so someone who takes over a machine that backs up off-site could delete the off-site backups of every machine (there is no bucket lock yet: a key that can write can also delete); use a key limited to that one bucket. Each Runner backs up its own apps with restic (restic 0.18.1, pinned by digest, in a short-lived container that gets only the app's data read-only and the local repository), always into a local repository under its workspace (`backups/restic`) and, when storage is set, into its own repository `runner-<id>` in the bucket; snapshots are tagged `app-<app id>`. An app's data folder and labeled Compose volumes are copied to the local repository while the app is paused; the app resumes even if the copy fails or is cancelled (when the Runner or its machine stops during the copy, the app resumes as soon as the Runner is back, and the next backup removes the lock that was left behind), and only then is that same snapshot sent to the bucket with `restic copy`, so the bucket holds exactly the consistent local copy. A failed pause, resume or cleanup of old backups is reported as an error for that app. Storage keys and the repository password reach restic through its environment only and are never written to the Runner's disk; the server empties the stored request once the command ends. If the machine has less free disk than the app's data plus 1 GiB, the app is skipped and the result names it. The storage address must be https without a user name or password, and the server does not follow redirects from it. Changing the storage, allowing a Runner and starting a run by hand are recorded in the audit log. Without storage, backups stay on the same machine and are lost with it. When the storage refuses the key (401 or 403), the apps are still copied on their own machine and the result says why nothing went off-site. Runners older than this release answer that the command is unknown.

## Take or list a backup

```bash
sudo bash /opt/automaton-server/backup.sh            # back up now
sudo bash /opt/automaton-server/backup.sh --list     # list backups (as root, leave out sudo)
sudo systemctl list-timers automaton-backup.timer    # next scheduled run
```

These backups live on the same server. Also turn on your hosting provider's backups and copy `/opt/automaton-server/backups/nightly` and `/etc/automaton` to encrypted storage elsewhere.

Off-site copies are made by the server itself: enter your storage once on the Backups page's Storage tab (see below). The Backup Warden app is retired and no longer in the catalog. If you used it, enter the same bucket and keys on the Storage tab, check that new copies appear in the bucket, then remove the app from its Settings > Danger Zone. Copies it already made stay in your bucket until you delete them; they are encrypted with your backup key, so keep that key. Keep the backup key separately so a clean server can decrypt an archive.

## Restore

Restoring replaces the whole database and keys. Everything written after that backup is lost. Runners keep their registration and apps keep running on them. App data on this host comes back as it was at backup time; deploys made after the backup are not restored, and apps created after it are unknown to the server. List names first with `sudo bash /opt/automaton-server/backup.sh --list`.

```bash
sudo bash /opt/automaton-server/restore.sh automaton-20261101T031500Z
```

It verifies checksums, asks you to type the server's domain (for automation, `--confirm example.com`), saves the current state as a new backup, stops the services, restores, starts and checks Studio. Afterwards a system administrator's **Home** lists the approved connections between apps that came back with the backup: remove those that were removed after it, use **New token** (under Details on the asking app's Connections tab) where the token was renewed after it, and dismiss the rest. A backup from an older server version restores onto a newer one; the reverse is not supported.

**Restore drill.** Once a week the server asks each online Runner to prove its backups restore: the Runner runs `restic check` on its local repository, then restores the newest backup of one app inside a throwaway container (so no copy stays on the server) and counts the files. The result per Runner (apps held, apps restored, files, seconds, or the error) is kept on the server and served at `GET /api/admin/installation/backup-storage/drills`; a system administrator can run it now with `POST .../drills/run`. A damaged repository shows as failed with the reason. It never touches the app's live data.

### Restore one app

Deleting an app removes its data, so you can restore just that app's data from a backup without touching the database or other apps:

```bash
sudo bash /opt/automaton-server/restore.sh automaton-20261101T031500Z --app <app id or Compose project>
```

The app id is the one in Studio's URL for the app; for a Compose app use its project name (`pdf-summarizer`). If the id is not in the backup, the command lists what is. The app's containers are stopped, its data replaced with the backed-up files, and the containers started again. The app itself must already exist (redeploy it first if you deleted it); a Compose volume that no longer exists is recreated. A safety backup is taken first.

In Studio, a system administrator opens the app, goes to **Backups** and sees when its data was last backed up, the next backup and the backups that hold it. **Restore…** on one of them asks you to type the app's name, takes a safety backup first and shows the result; it uses the same root unit as below. The server's Backups page links there. A deleted app has no page, so restore it with the command above after redeploying it.

An app that holds the approved `backups:restore` permission (an app must ask for it) can do the same for a system administrator: it offers the apps in the chosen backup, and after the administrator types the app's name it asks the server to run `restore.sh --app` through the root unit `automaton-backup-restore.path` (installed by `backup.sh --install-timer`, which updates run). A safety backup comes first, and the result is shown as it runs. Only a system administrator can start it, only for a backup still on the server, and it cannot restore the database or the whole server.

On a new server the Runner's workspace volume has a different name. If the host has exactly one Runner workspace volume, web app data is restored into it and the command says so; with none, install the Runner first, and the app is skipped.

To move to a new server, install the same release there, copy a backup folder into `/opt/automaton-server/backups/nightly/`, restore it, and copy `/etc/automaton` if existing sessions and Runners must keep working.

### Restore one app on its Runner

A system administrator restores one app on the machine it runs on with `POST /api/admin/installation/backup-storage/apps/<app id>/restore` and a body such as `{"source": "local"}` (the default) or `{"source": "storage"}`. Optional `runnerId` picks the Runner when the app runs on several (otherwise its default one) and `fromRunnerId` the Runner whose off-site repository to read (default: the same Runner). The server sends the command to that Runner with the repository passwords; no app data passes through the server, and each call is recorded in the audit log. The Runner: If the app's Runner is offline, the call answers at once with a message naming the Runner and holds no backup lock; a Runner that goes offline during the restore ends the call within a minute or so the same way.

1. for `storage`, fetches the newest snapshot of the app from the bucket into its local repository (storage access is sent only to Runners a system administrator owns or allowed);
2. pauses the app;
3. takes a safety backup of exactly the data the restore overwrites (the app's data folder and labeled volumes), tagged `safety-app-<app id>`, keeping the newest 3;
4. restores the newest snapshot over it, removing files that were added after the backup, and resumes the app, also when the restore fails (the safety backup stays) or is cancelled; once it has started to replace the data it always finishes, even if the Runner stops: the app then starts when the restore ends. If the restore itself is stopped, for example because the machine restarts while the data is being replaced, the data may be incomplete, so the app stays stopped and says so; restore it again. The safety backup from before the first try is kept. Until the restore ends the app cannot be deployed, restarted, resumed or deleted, and a restore does not begin while the app is being started or deleted: each says so, and you try again. Apps that were given access to this app's data volumes are stopped too while the data is replaced and cannot be started; those that ran start again when the restore ends, also after a restore that was cut off.

The result names the safety snapshot and the restored one. Data of other apps is not touched. The server's backup no longer archives app data (each Runner's restic backups hold it). Backups made before restic (the `app-data` archives of an older server backup) still restore with `restore.sh --app` as above.

A Runner's repository stays in the bucket, with its password in the server, when the Runner is removed. There is no way to delete it yet (no endpoint or Studio action), so it stays. `GET /api/admin/installation/backup-storage/removed-runners` lists the repositories of Runners that no longer exist (name, last backup, apps, whether it reached the current storage). After the server itself was lost, restore it first as above; re-enrolling a Runner does not restore anything by itself: move the apps to the new Runner and call `restore-from` below for each re-enrolled Runner. That same list shows what has no machine yet. To restore every app on a replacement Runner in one call, move the apps to it (when the old Runner is gone for good, an administrator runs `automaton set-runner <new Runner> --abandon-offline-runtime`, which moves the target without cleaning the lost machine; it is refused while the old Runner is online), then delete the old Runner (`DELETE /api/runners/<id>?abandonOffline=true`; its repository stays), deploy the apps, then `POST /api/admin/installation/backup-storage/runners/<new Runner id>/restore-from/<old Runner id>`: it restores each app on that Runner from the old repository and returns one line per app, so an app with no backup shows its error and the others still come back.

To bring an app back on a replacement machine, enroll the new Runner, deploy the app on it so its volumes exist, then restore with `{"source": "storage", "fromRunnerId": "<old Runner id>"}`. By hand, on the new machine with the old Runner's repository password (`RESTIC_PASSWORD`), the storage keys (`AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`) and restic 0.18:

```bash
export RESTIC_PASSWORD=... AWS_ACCESS_KEY_ID=... AWS_SECRET_ACCESS_KEY=...
restic -r s3:<endpoint>/<bucket>/runner-<old Runner id without dashes> snapshots --tag app-<app id>
restic -r s3:<endpoint>/<bucket>/runner-<old Runner id without dashes> restore latest --tag app-<app id> --target /restore
```

Then stop the app, copy `/restore/source/data` into the app's folder under the Runner workspace (`data/<app id>`) and each `/restore/source/volumes/<name>` into the volume of the same name, and start the app. Clear `/restore` afterwards, since it holds the app's data.

## Restore on a clean second server from an off-site archive

Proven on a fresh server: install the same release (or newer) there, then:

1. Download the newest `.tar.age` archive from your off-site storage.
2. Decrypt it with the backup key from your password manager (saved to a file named `backup-key`; `restore.sh --archive <file> --key <file>` takes it directly) using the release's age image:

   ```bash
   AGE_IMAGE=$(grep -m1 '^AGE_IMAGE=' /opt/automaton-server/release.env | cut -d= -f2-)
   docker run --rm -v "$PWD":/data "$AGE_IMAGE" age -d -i /data/backup-key -o /data/backup.tar /data/automaton-YYYYMMDDTHHMMSSZ.tar.age
   ```
3. Extract it into the backups folder: `sudo tar -xf backup.tar -C /opt/automaton-server/backups/nightly/`. It then shows in `backup.sh --list`.
4. Restore it: `sudo bash /opt/automaton-server/restore.sh automaton-YYYYMMDDTHHMMSSZ --confirm your-domain`.

Every release is checked this way: the release install check installs the release, creates an app, takes a backup, installs a second fresh server, restores the backup there with `restore.sh --archive <file> --key <file> --confirm <domain>`, then signs in with the first server's password and finds the app and its data. A wrong key stops the restore at decryption and changes nothing.

Users, projects, Runners and secrets come back, and new deployments work. Runners installed before the backup stay attached to the old server until you re-enroll them.

## Servers installed before the key was kept off the server

A new install shows the private key after the first system administrator signs in (**Save your backup key**), whether the password was set on the setup page or through a password link, and deletes the server's copy when you paste the saved key back and it matches. **Test my key** on the Backups page does the same check at any time without deleting anything; the pasted key is used in memory only. Only that signed-in person can read it; API keys are refused. If you skipped that step, or on an older install, the key is still in `/etc/automaton/secrets/backup-key` and the Backups page warns about it with the commands to read and remove it. Once you have saved it (`sudo cat /etc/automaton/secrets/backup-key` into your password manager) and checked that you can read it back, remove both copies: `sudo shred -u /etc/automaton/secrets/backup-key` and `sudo rm -f /var/lib/automaton/backup/key-handover/backup-key` (the command on the Backups page removes both). If you remove only the first, the next backup run deletes the other. Updates and nightly backups keep working: they only need `/etc/automaton/backup-recipient`, never create a new key while it exists, and keep encrypting to the same recipient. Do not delete the recipient file.

## Warnings about what a backup might miss

Each backup also checks for lost coverage and writes warnings (a `warnings` list in the backup status file `backup.json` in the server's status folder, for the newest backup and for each one). A warning never fails the backup. It names the app when:

- an app container has files in a writable volume or folder that is not an app data folder or Compose volume the backup covers, or in its own container layer (temporary files are ignored);
- an app that was in the previous backup is missing, or its data shrank by more than half;
- the database dump shrank by more than half.

Backing up those places is not done; move the data into the app's data folder.

### Apps on other machines

When an app runs on a Runner on another machine, its data is not in the backup. Each backup lists these apps: the backup command prints `App <name> runs on another machine`, Studio's **Backups** page lists them under "Not backed up: runs on another machine", and the app's **Backups** tab says the same. Nothing is shown when every app runs on the server's own host. Protect those apps' data on their own machine.

A provider's server backup may skip attached volumes (Hetzner's does), so Docker data kept on such a volume is not in it.

## Proof that the latest backup restores

`automaton-restore-check.timer` runs `restore-check.sh` weekly, once right after the first backup, and when a `restore-check.json` request file arrives in the backup request folder. It restores the newest `database.dump` into a throwaway PostgreSQL with no network, compares table and row counts with the `table-counts.txt` recorded in the backup (growth of the live database never counts; a backup made before that file existed only has its tables checked and says "row counts not compared"), reads every app-data archive of an older backup to the end, and checks `SHA256SUMS` and that no app's data shrank by more than half. If the backup key is on the server it also decrypts the newest `.tar.age` and checks that file; otherwise the status says "encrypted file not tested". The throwaway database and its volume are removed on every exit path, and the live database and apps are never touched.

The result is the `restoreCheck` object in `backup.json`: `state` (`proven`, `failed`, `skipped` or `off`; absent until the first check), time, what was checked, table and app counts, restore seconds, `nextRunAt`, and `history` with the last 90 results, newest first. A check is skipped, with the reason, when free disk space is too small, the server is busy or a backup is running. Switch it off with `check=off` in `/etc/automaton/restore-check-settings` (the default is on; `schedule=daily|weekly|monthly`). Run one now with `sudo bash /opt/automaton-server/restore-check.sh`.

## Alerts when something is missing

The installer also sets up `automaton-watchdog.timer`, which runs on the machine itself (outside the containers) every 5 minutes, so it still works when Automaton is down. It alerts when:

- a server container is missing or stopped ("Automaton is down: api, worker missing"). If every data volume still exists, it starts them again with `docker compose up -d` and says so;
- a data volume is missing ("data volumes are missing: restore from backup"), with the exact `restore.sh` command. It never restores by itself and never starts containers then, because that would create an empty database;
- Studio does not answer;
- the last backup failed, or is more than 26 hours old.

The same problem is sent once, again every 6 hours while it lasts, and a "recovered" message follows. Set where alerts go in `/etc/automaton/alerts.json` (root only):

```json
{"webhookUrl": "https://hooks.slack.com/services/...", "emailTo": "you@example.com"}
```

The webhook can be Slack, Discord, Telegram (`https://api.telegram.org/bot<token>/sendMessage?chat_id=<id>`) or any URL that accepts a JSON `POST` with `text` and `content`. Email goes straight through the SMTP in `EmailConfig` of `appsettings.Production.json`, to `emailTo` or else `EmailConfig.AdminEmail`. Without a destination, problems only appear in `sudo journalctl -u automaton-watchdog.service`. To stop the containers for maintenance, first run `sudo systemctl stop automaton-watchdog.timer`, and start it again afterwards. Send a test message with `sudo python3 /opt/automaton-server/watchdog.py --test`.

## Verify it worked

```bash
curl -fsS https://api.example.com/health
automaton installation-status
```

Expected: `{"status":"ok"}` from `/health`, and `automaton installation-status` shows your version and counts your users and apps.

## Common errors

- **Studio shows a Backups error.** The last backup failed or is over 36 hours old. Check `sudo journalctl -u automaton-backup.service`.
- **Restore refuses.** Pick a name from `--list`; it must match a folder in `backups/nightly`.

**Email when a backup fails.** When a backup or a restore check goes from fine to failed, each system administrator with an email address gets one email naming the server and a short reason, with a link to the **Backups** page; when it works again they get one more. A backup that keeps failing does not send a message each night. The server's email settings are used; with none set up, nothing is sent. The **Email when a backup fails** switch on the **Backups** page turns the emails off (`GET` and `PUT /api/Install/backups/alerts`, `{"enabled": false}`); it is on by default.

**Alerts tab: webhook, stale copy, check-in and off-site check.** The **Alerts** tab on the **Backups** page holds the email switch and two addresses, entered like passwords and never shown again: a *webhook* (Slack, Discord or any URL that accepts a JSON `POST` with `text` and `content`) and a *check-in* address. The webhook gets one message when a backup or restore check fails, when no new off-site copy has arrived for 26 hours (also when every attempt since the last one failed), or when the latest server backup is missing from the off-site storage (checked every 6 hours), and one when each works again. The check-in address is called once after every good backup, so a monitoring service such as Healthchecks can tell you when the calls stop. **Send a test alert** posts to the webhook and emails the administrators. The off-site tile on **Overview** says when the copy was last verified. Both addresses need `http://` or `https://`.
