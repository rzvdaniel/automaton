---
title: First steps
description: A short checklist for a new administrator after the install, to secure the server, set up email, invite people, share the first app.
order: 6
---

# First steps

You installed Automaton and signed in to Studio. Work through this list once. Each step is short and links to the page that explains it.

> **AI agent?** You can read the pages, explain the steps, invite people once they name the addresses and set who can open an app. Only the person saves the backup key, scans the two-factor code, types the SMTP password and storage keys, and approves permissions. Never ask for them in chat.

A system administrator sees the same steps as **Finish setting up your server** on Home, with how many are done. **Hide** keeps one line on Home and **Finish setup** in the menu until every step is done; all steps stay under **Server → Setup**. Steps that do not apply to you (email, off-site storage, inviting people, the first app) can be marked **I don't need this**, and that can be undone.

1. **Save the backup key.** Studio shows it once in the **Set up your server** guide, on the step **Save your backup key**. Put it in a password manager and paste it back. Without it a restore is impossible. See [Install](./install) and [Back up and restore](./backup-restore).
2. **Turn on two-factor.** Open **Settings → Account**, find **Two-factor** and scan the code with an authenticator app. Save the recovery codes.
3. **Set up email.** **Settings → Email**, then send a test message. See [Set up email](./email).
4. **Set up off-site backups.** **Backups → Storage**, enter any S3-compatible storage with a key limited to one bucket. See [Back up and restore](./backup-restore).
5. **Invite people.** **People → Invite people**: enter the address, pick a team and a role. Without email, use **Create with password**. Roles in a team:

   | Role | Can do |
   |---|---|
   | App user | Opens the apps shared with them. Sees no development tools. |
   | Developer | Creates and manages projects and builds apps. |
   | Team admin | Everything a developer does, plus managing the team's members. |

   Inside a project the roles are Project admin (manages members and settings), Developer (creates and edits apps), App user (views and runs apps) and Viewer (read-only). A system administrator manages the whole server.
6. **Install or build an app, and choose who can open it.** See [Build an app](./build-an-app). On the app page, **Who can open it** offers **Only me**, **People I choose**, **A team**, **Everyone on this server** and **Anyone on the internet**. A new app is private.
7. **Approve an app's permissions.** An app asks for what it needs (for example `notify:email`). Open the app, read each permission and select **Approve** only for what the app should do. Check first that you know where the app came from. See [Security overview](./security).
8. **Connect your AI.** **Settings → Connect your AI**. See [Work with AI](./work-with-ai).
9. **When something breaks.** [When something goes wrong](./when-something-goes-wrong).
