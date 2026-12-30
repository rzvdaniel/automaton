# ADR 0005: An app uses another app only through an approved connection

Status: Accepted (30 December 2026), for #2441. The mock was approved on 11 December 2026.

## Context

- Apps run on networks of their own and cannot reach each other (#2696, #2698). An app that needs another one has no safe way to it today: the other app must be public, or share a password.
- Traefik asks the API whether a person may open a private app. On its way that question loses the address and the method of the request, so it cannot decide "may search, may not delete".
- App permissions (`permissions` in `automaton.json`) already work like this for Automaton's own API: the app asks, an administrator approves, and the app gets a key.
- The API can already send a request to an app on any machine, through the gateway or its tunnel.

## Decision

An app calls another one through the API, with a token for that one connection. The API checks the connection and the path on every request and sends the request on.

```mermaid
flowchart LR
    A[Log Stats] -->|token| T[Traefik]
    T --> C[API: approved? path allowed?]
    C --> G[Gateway of the other app's machine]
    G --> B[VictoriaLogs]
```

The app that offers something declares it in `automaton.json`:

```json
"offers": [{
  "name": "search",
  "summary": "Search and read all logs",
  "cannot": "Write or delete logs, or change settings",
  "sensitive": true,
  "allow": [{ "methods": ["GET", "POST"], "path": "/select/logsql/*" }]
}]
```

The app that needs it declares:

```json
"connections": [{ "name": "LOGS", "app": "victorialogs", "offer": "search" }]
```

It then finds `LOGS_URL` and `LOGS_TOKEN` in its environment.

| Question | Decision | Reason | Rejected |
|---|---|---|---|
| Way | An address on the API: `/app-connections/<connection>/<path>`. | The API checks exactly the path it sends on, it works across machines, and removing works at once. | Opening the network between two apps: no limits on paths, and only on one machine. The other app's own address: the check there does not see the path. |
| Token | One per connection, created when the app is first deployed, worthless until approved. | Approving needs no restart of the app. | A key per app: removing one connection would touch the others. |
| Who chooses the other app | The person who manages the asking app, when more than one copy is installed. | A name in a file proves nothing: another app can use the same name. | Connecting to the first app with that name. |
| Who approves | The person who manages the offering app. An offer marked `sensitive`, and every offer of an app that holds an Automaton permission, needs a system administrator. | They answer for the data. An app must not lend its Automaton rights to others. | Only administrators: nobody else could connect their own two apps. |
| What the other app sees | The header `X-Automaton-App` with the ID of the calling app. Never the token, a cookie or a person. | It can log or limit the caller. | Passing on the visitor: the app acts for itself. |
| An app asks for more | The old approval goes on for what it covered. The new part waits. | An update must not widen access or break the app. | Stopping the connection until it is approved. |
| The other app widens its offer | The approval keeps the paths it was given for. The new ones wait. | The approver saw the old text and paths. | Following the offer. |

## Rules

- Paths are checked as received. A path with a dot segment, a backslash, a double slash or an encoded `/`, `\`, `.` or `%` is refused. `/x/*` means the folder and all below it; without `*` it means exactly that path.
- Only `GET`, `HEAD`, `POST`, `PUT`, `PATCH` and `DELETE`. No WebSockets in the first version.
- Not approved, removed, or the wrong token: always the same 403. A path that is not allowed: 403 that says so. The other app is paused or away: 503.
- The API stores the token's hash, and a protected copy to give to the app, like app permissions. Removing a connection deletes both; a new approval creates a new token at the next deploy.
- An app's key, a Runner key and the MCP server cannot approve, choose or remove. An approval from the CLI is marked as such in the audit log and on Home.
- Both apps must be active, and the approver must still manage the offering app when they approve. A later change of owner does not end the connection; the new owner sees it.
- Requests, approvals, rejections and removals go to the audit log. Uses are counted per connection (last used), without paths or content.
- Limits per connection: 20 requests at once and the app's normal size limit, so one app cannot use up the API.
- A rejected request stays visible and can still be approved. It does not notify again until the app asks for something else.
- People who can open the asking app may see data of the other app through it. The approval text says so.

## Steps

| Step | Result |
|---|---|
| 1. The two parts of `automaton.json`, the data, approving through the API and CLI, and the audit log | Apps can ask and people can decide; nothing is reachable yet |
| 2. The address on the API, with the path check | An approved app can use the other one |
| 3. Studio: the Connections tab, Home and the notification, as in the mock | Everything can be done in Studio |
| 4. The install page, the warning when an app is removed, and the MCP server's read-only view | The rest of the mock |
| 5. VictoriaLogs offers "search", and one app of the catalog uses it | The first real use, checked on the test server |

## Not solved here

- An app that is public can still be used by anyone, without a connection.
- Addresses outside Automaton: #2693.
- Live connections (WebSockets), and a map of all connections.

## Tests

- In CI: refused before approval, allowed after, refused at once after removal; each path trick from the rules is refused; another connection's token is refused; a person who does not manage the offering app cannot approve; an app's key cannot approve.
- In CI: an update that asks for more keeps the old rights only, and so does an offer that grows.
- On the test server: the same with two apps on two machines.

## Owner's decisions

Decided on 30 December 2026:

1. Requests between apps go through the API.
2. The manager of the offering app approves; sensitive offers need a system administrator.
3. When an update asks for more, the old connection keeps working and only the new part waits.
