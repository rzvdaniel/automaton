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
| Token | One per connection, created when the other app is chosen, which restarts the asking app; worthless until approved. | Approving needs no restart of the app. | A key per app: removing one connection would touch the others. |
| Who chooses the other app | `app` is only a hint, matched with the catalog name. A person who manages the asking app always confirms the exact app, also when there is only one; the connection stores its ID. Until then the request says "Choose the app", or "Not installed". | A name in a file proves nothing: another app can use the same name. | Connecting to the first app with that name. |
| Who approves | The person who manages the offering app. An offer marked `sensitive`, and every offer of an app that holds an Automaton permission, needs a system administrator. An app that holds a data grant counts the same. | They answer for the data. An app must not lend its Automaton rights to others. | Only administrators: nobody else could connect their own two apps. |
| What the other app sees | The header `X-Automaton-App` with the ID of the calling app. Never the token, a cookie or a person. Every other way into an app removes this header. | It can log or limit the caller, and nobody else can pretend to be one. | Passing on the visitor: the app acts for itself. |
| An app asks for more | The old approval goes on for what it covered. The new part waits. | An update must not widen access or break the app. | Stopping the connection until it is approved. |
| The offer changes | A request must fit the approval, the current offer and what the asking app declares now. New paths wait for approval, withdrawn ones stop at once. A renamed offer is a new one. | The approver saw the old text and paths, and the offering app may take back what it gave. | Following the offer. |

## Rules

**Requests**

- The API reads the path as it was sent and sends on exactly the text it checked. Only plain ASCII characters are allowed; `%`, `;`, `\`, a double slash and dot segments are refused. Capital letters count. `/x/*` means the folder and all below it; without `*` it means exactly that path. The query and the body are not checked, and the approval says so.
- Only `GET`, `HEAD`, `POST`, `PUT`, `PATCH` and `DELETE`. No WebSockets in the first version.
- Only a fixed list of request headers is sent on. All `X-Automaton-*`, `X-Forwarded-*`, `Forwarded`, `Cookie`, `Authorization` and method or address override headers are dropped. The host is the offering app's own address.
- The token is accepted in a header only, and there is no CORS, so a browser cannot open an answer as a page on the API's address. Answers lose `Set-Cookie`, `X-Automaton-*`, `Clear-Site-Data`, `Service-Worker-Allowed`, HSTS and CORS headers, and get `nosniff`, `no-store` and a sandbox policy. A redirect is refused unless it stays inside the connection.
- Not approved, removed, or the wrong token: always the same 403. A path that is not allowed: 403 that says so. The other app is paused or its machine is away: 503. It runs but does not answer: 502.
- The token is checked before the general request limit, and an Automaton API key is never read from this address. Limits: 20 requests at once per calling app, a limit for the whole server, a time limit and the app's normal size limit per request, and a separate count for wrong tokens. Many wrong tokens from one address never refuse a right one, because apps on one machine share an address, and they take no place in the limit of the server. At most 32 tokens are checked at once, and the API logs one warning a minute for such an address. Known limit: ten apps with 20 slow requests each fill the limit of the server (200) for up to 2 minutes.
- An app cannot connect to itself.

**Approving**

- Approving, choosing and removing need a person signed in to Studio, or a key made for approvals. An ordinary developer key, an app's key, a Runner key and the MCP server cannot do it, so a pipeline cannot deploy a request and approve it. One person who manages both apps may approve.
- The approval carries a fingerprint of the two apps, the methods, the paths and the texts that were shown. It is refused if any of them changed meanwhile.
- `summary` and `cannot` are claims of the offering app. They are shown as short plain text next to the real methods and paths, the asking app's address, owner and source, who can open it, and other connections it has.
- The administrator rule is checked on every change, not only when approving. The connection waits for a system administrator when the offering app gets an Automaton permission, when the offer becomes `sensitive`, or when the offering app has a sensitive connection itself. Removing the `sensitive` mark needs an administrator too, and an offer whose paths overlap one that is or was sensitive counts as sensitive until an administrator decides.
- When the asking app becomes public, gets `openPaths` (anyone on the internet can call those), or is shared with everyone on the server, its sensitive connections stop until they are approved again.
- An approval from the CLI is marked as such in the audit log and on Home.
- A rejected request stays visible and can still be approved. It does not notify again until the app asks for something else.

**Life of a connection**

- It belongs to the two app IDs. A copy, an import or a new install starts without connections. Deleting either app deletes them. Choosing another app ends the approval and the token.
- It stops when the asking app no longer declares it, and when either app is not active.
- Moving the asking app to another owner or project needs a new approval. When the offering app moves, the connection stays and the new owner sees it.
- Removing works at once, also while two API versions run side by side: no answer about it is cached, and running requests are ended within 5 seconds.
- The API stores the token's hash, and a protected copy to give to the app, like app permissions. Removing deletes both. Choosing an app again creates a new token and restarts the asking app, as for app permissions. The token can be renewed and is masked like a secret.
- `<name>_URL` and `<name>_TOKEN` cannot clash with a secret, a setting or a name that starts with `AUTOMATON`.
- After a server is restored from a backup, Home lists the restored connections, because removed ones can come back.

**Records**

- Requests, approvals, rejections and removals go to the audit log. Uses are counted per connection (last used).
- The path and the query of these requests stay out of every log, the proxy's included. The proxy needs a route with `observability` for it. Traefik before 3.3 refuses all its route files when one has that option, and before 3.4.1 a path with encoded dots could use it to hide other requests from the log, so the installer and the updater write it, and the updater only after asking the running Traefik for its version.

## Steps

| Step | Result |
|---|---|
| 1. The two parts of `automaton.json`, the data, choosing and approving through the API and CLI, and the audit log | Apps can ask and people can decide; nothing is reachable yet. The CLI uses the key for app permissions, so until step 3 only a system administrator can approve |
| 2. The address on the API with all rules for requests, the removal of `X-Automaton-App` everywhere else, and the proxy's log without these paths, also on installed servers | An approved app can use the other one |
| 3. Studio: the Connections tab, Home and the notification, as in the mock | Everything can be done in Studio |
| 4. The install page, the warning when an app is removed, the list of connections after a restore, and the MCP server's read-only view | The rest of the mock |
| 5. VictoriaLogs offers "search", and one app of the catalog uses it | The first real use, checked on the test server |

## Not solved here

- An app that is public can still be used by anyone, without a connection.
- Addresses outside Automaton: #2693.
- An asking app that runs on Compose or is a static site: they receive no secrets, so no token.
- Live connections (WebSockets), and a map of all connections.

## Tests

- In CI, requests: refused before approval, allowed after, refused at once after removal; path tricks through the whole chain; forged headers, also at the app's normal address; headers and redirects in answers; another connection's token.
- In CI, approving: a person who does not manage the offering app, an app's key, a Runner key and a developer key are refused; an outdated fingerprint is refused; the MCP server lists connections and has no tool that changes them.
- In CI, changes: an update that asks for more, an offer that grows or shrinks, a permission granted later, a copied app, a deleted and reinstalled app.
- On the test server: the CLI script and the Playwright check of the issue, with two apps on two machines.

## Owner's decisions

Decided on 30 December 2026:

1. Requests between apps go through the API.
2. The manager of the offering app approves; sensitive offers need a system administrator.
3. When an update asks for more, the old connection keeps working and only the new part waits.
