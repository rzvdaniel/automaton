---
title: A tour of Studio
description: Where to find your apps, the catalog, people, the server and backups in Studio, and what you can do on each page.
order: 6
---

# A tour of Studio

Studio is the website of your own Automaton server. Your AI builds and deploys; you use Studio to look, share and decide. The menu on the left has one page per area. Some pages, such as Backups, are for administrators.

## Apps

![The Apps page lists every app on the server with its state](./studio/apps.png)

Everything running on your server.

- **Open an app** to see its Overview, Activity and Docs, and to open the app itself.
- **Search and filter** by web apps, actions or stopped apps.
- **Pause** an app, or choose who can open it. Every app starts private.

To add one, press **New app** or **From the catalog**, or just ask your AI.

## Catalog

![The Catalog page lists apps you can install](./studio/catalog.png)

Ready-made apps you can install on this server.

- **Install** an app. Studio shows which permissions it asks for before you approve.
- **Update** an installed app when a new version is available.
- **Add a catalog** of your own, or **Install from URL**. See [Catalog files](./build-an-app#catalog-files).

## People

![The People page lists members and teams](./studio/people.png)

Who can use this server, and the teams they share apps in.

- **Invite people** by email, or **Create with password** when they have no email access. Sign-up is closed, so this is the only way in.
- **Search** members and see their role and how many apps they own.
- **New team** to share apps with a group.

## Server

![The Server page shows the version, health and Runners](./studio/server.png)

The state of the machine your apps run on.

- **Check the version** and read the release notes. **Check now** looks for a newer one; to upgrade, see [Update the server](./install#update-the-server-and-runners).
- **Read health:** memory, disk and the nightly cleanup.
- **See Runners** on the second tab, the machines that run apps. To add one, see [Add a Runner](./install).
- **Inspect every app** on the third tab, **Apps** (administrators): each app's owner and health, search, a **Waiting for approval** filter and a **Failing** filter. The tab shows a badge such as `2 failing` while any app is failing. Administrators can open an app's **Admin** tab to see its health and to unpublish or hide it; only system administrators run another person's private app (**Open app**), open their files (**Source**, **Docs**) or approve permissions.

## Backups

![The Backups page shows the last, next and off-site backup](./studio/backups.png)

Nightly copies of the database and the keys that decrypt it. Administrators only.

- **See** on the **Overview** tab when the last backup ran, when the next one will, whether a copy leaves the server, and anything that needs your action (a failed or overdue backup, the backup key still on the server). Click a command to copy it.
- **Back up now** before a risky change.
- **Restore the whole server** from the **History** tab: open a backup to see the command to run on the server; see [Back up and restore](./backup-restore).

## Also in the menu

**Home** is the start page. **Admin** holds server-wide settings. **Settings** has tabs: **Account** (profile, password, two-factor), **Appearance** (light or dark theme, editor font size), **Connect your AI** (the commands to connect Claude or the CLI), **API keys** (keys for scripts and CI) and, for system administrators, **Email** (a `!` shows while email is not set up). A link such as `/settings#keys` opens a tab directly. **Documentation** opens these pages.
