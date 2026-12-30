# ADR 0004: Two API versions side by side during an update

Status: Accepted (29 December 2026). Step 7 of [ADR 0003](0003-app-gateway.md).

## Context

- A server update replaces the API container. On production (0.2.285) the API and the store were away for 17 seconds and Studio for 12. Public apps on the main server were not. Private apps wait for the API, because Traefik asks it about each visitor, and so do apps on other machines, because their traffic goes through it.
- The new API changes the database when it starts. If the update then fails, the updater restores the database from the backup, and anything written after the backup is lost.
- 26 of the 34 migrations since the first PostgreSQL one only add tables, columns or indexes. Eight do something the rules below do not allow.
- The API also does background work (deployments, schedules, cleanups, alerts, app routes, messages from RabbitMQ) and keeps Runner connections in memory. Two APIs that both do this would do it twice.

## Decision

The new API starts next to the old one, on the same database. Traefik moves to it when it is ready. Then the old one finishes its open requests and stops.

```mermaid
sequenceDiagram
    participant U as Updater
    participant O as Old API
    participant D as Database
    participant N as New API
    participant T as Traefik
    U->>N: start (old keeps answering)
    N->>D: add what is new
    N-->>U: ready, no background work yet
    U->>T: send visitors to the new API
    U->>O: stop background work, finish open requests
    N->>D: take the "active" lock, start background work
    U->>O: remove
```

| Question | Decision | Reason | Rejected |
|---|---|---|---|
| Database | One, shared by both versions. | There is one truth, and nothing to synchronise. | A replica with sync in both directions: both sides write during the switch, so the same row can change twice, and the sync must translate between two structures. A read-only replica: the new API must write. |
| Database changes | Add first, remove in a later release. The old version ignores what is new. | Both versions work at every moment, and going back needs no restore. | Changing in place. |
| A release that cannot do this | It says so, and the updater replaces the API as today, with the short gap. | Some changes are not worth two releases. | Forbidding them. |
| Two containers | Compose runs the service `api` twice for a moment (`--no-recreate --scale api=2`). | The service keeps its name, so backup, restore and support commands do not change. | Permanent blue and green services. |
| Switch | The updater rewrites the API address in Traefik's edge file. Private apps follow, because Traefik asks the API through its public address. | Traefik loads it without a restart, and open requests finish on the old API. | Both APIs behind one name: visitors would alternate between versions. |
| Background work | Only the API that holds a PostgreSQL lock does it, reading messages included. | If it stops, crashes or loses the database, the lock is free and the other one can take it. | A setting: after a crash nobody, or both, would work. |
| Other machines | Their gateways open a tunnel to the new API before visitors move, and keep the old one until then. | Their apps would otherwise be away until the tunnel is back. | Moving tunnels between processes. |
| Worker | Replaced after the background work has moved, as today. If the update goes back before that, the old one was never stopped. | It has no visitors, and its messages wait in RabbitMQ. | Two Workers. |
| Studio | The same way, without the database part. | It only serves files. | - |

## Rules

- A migration may add a table, a nullable column, a column with a default, or an index that is not unique. A unique index or a foreign key is allowed on a table that the same migration creates, if it does not keep the old version from deleting rows elsewhere. Anything else (dropping, renaming, changing a type, a unique index or a foreign key on an existing table, SQL) needs a line with the reason in `docker/install/stop-first.txt`. CI refuses such a migration without it (`SideBySideMigrationTests`).
- The release names the oldest version it can run next to (`side-by-side-from` in its bundle): itself when that file has a new line, otherwise what the release before it said. The updater compares it with the installed version, because a server can skip releases. If the installed one is older, it replaces the API as today.
- A migration waits at most 5 seconds for a table lock, and one statement may run for at most 30 seconds, because building an index blocks writes to its table. The new API sets these limits itself when another API holds the lock for background work. Then the new API stops and the old one carries on.
- An API that loses its database connection stops its background work before the lock can be taken by the other one.
- Files that both APIs can write, first of all the app routes, are written under a second database lock, and the writer reads the database only after it has that lock. So an older list never replaces a newer one: an app that was just made private stays private. (Changed while building step 3: passing each route change to the active API and waiting for it would have added a way to fail without protecting more.)
- `SIGUSR1` tells the active API to finish its running deployments and give up the lock. The holder saves whether it stopped its work cleanly. If it did, the next API starts at once. If not, it waits 60 seconds first, because an API that lost its session can need 52 to notice and stop. With one API this also applies after a crash, a database restart or a restore. Work that does not stop keeps the lock until its API has exited.
- The active API finishes running host commands, backups and restores before it gives up the lock, however long they take, and deployments for at most 10 minutes. The next API ends the ones left from before its own start, and any older than a day.
- An API keeps its answers about who may open a private app (10 seconds) only after it has done the background work for a minute. Until then the other one could change access without it noticing.
- Both APIs share the saved list of Runner gateways, and the newest report of a Runner wins.
- CAP sends a message that is published while it is stopped only after about four minutes. The API holds such a message and sends it as soon as CAP runs again (`HoldingDispatcher`).
- RabbitMQ delivers a message again if an API stops before it confirms it, as today. Each handler accepts a repeat.
- During the switch, every Traefik file with the API's address (the edge file and `store.yml`) names one container. Afterwards they name the service `api` again, so a container that is recreated later is found. An update that stopped halfway is put right by the next update and by the watchdog, before either starts containers.
- The updater needs 600 MB of free memory for the second API (one uses about 300 MB). With less, it replaces the API as today and says why.
- While an app is reached through the API's tunnel, the updater first asks the old API, from inside its container, to move the tunnels. The old API asks each connected gateway to open a second tunnel, and a temporary Traefik route sends only those to the new API. It waits at most 20 seconds. After the switch, the old API closes the tunnels of the machines that did not answer or have an older Runner, so they reconnect to the new API at once. An installed version that cannot do this yet is replaced as before.
- The gateway opens the second tunnel once and does not renew it. If it breaks before the old API stops, the machine's apps are away until then.
- This is the default. `API_SIDE_BY_SIDE=false` in the `.env` of the installation turns it off, and the updater replaces the API as before. (Releases up to 0.2.288 needed `API_SIDE_BY_SIDE=true`.) The install check fails when the API, the store, Studio or a private app fails a request during a side-by-side update.
- The updater waits at most 15 minutes until the old API has handed over. If a backup or restore takes longer, it stops the old API anyway, as in every earlier update. Only the active API starts a backup, a restore or a drill, so two never run at once.
- If the new API is not ready, it is removed. The old one never stopped, and the added columns stay unused.
- After the switch the old API stays until the public checks pass, so going back is one change in Traefik. A release whose new values the old version cannot read is marked `stop-first` too.
- The backup before each update stays.

## Steps

| Step | Result |
|---|---|
| 1. The CI check for migrations, and the oldest version in the release (#2786, done) | Releases become fit for this; nothing changes for users |
| 2. Studio side by side | Studio answers during an update |
| 3. The lock for background work, messages and shared files (#2788, done) | Nothing changes with one API |
| 4. The updater runs two APIs, on the test server first, then everywhere (#2789, done) | API, store and private apps answer during an update |
| 5. Gateways of other machines open their tunnel to the new API first (#2790) | Their apps answer too |

An update uses the new way when the installed version already has step 3, so the release that brings step 4 still has the gap once.

## Not solved here

- The server itself restarting, or PostgreSQL or Traefik being updated.
- A copy of the database on a second server. It protects against a broken server and is worth its own record, but it does not help an update.
- Live connections (Studio's live view, the Runner's command connection) reconnect once, as today. A sign-in that is half done on the old API may have to be started again, as today.

## Tests

- In CI, the previous release's API runs its smoke test on a database that the new release has already changed.
- In CI, two APIs run on one database: each background job runs once, also after the active one is killed.
- In CI, an app is made private during the switch while the old API still finishes requests, and it stays private.
- The updater test covers: new API not ready, public checks fail after the switch, too little memory, installed version too old, `stop-first`, and an update that stopped halfway.
- The install check asks the API, the store, Studio and a private app during the update. None fails.

## Tried

On the test server with placeholder containers: `--scale api=2 --no-recreate` and a changed Traefik file, 589 of 589 requests answered during the switch. A request of 6 seconds that started on the old container finished there.

## Owner's decisions

Decided on 29 December 2026:

1. One shared database, no replica for updates.
2. A release that must change something in place may keep the short gap, and its release notes say so.
3. Servers with too little free memory keep today's way.
