# ADR 0003: App traffic through a gateway of its own

Status: Accepted (28 December 2026). The owner approved this record after the measurements in #2735.

## Context

- Visitors reach an app through Traefik, then the Runner's gateway (`RunnerRuntimeGatewayService`), then the app's container. The API is asked only whether a visitor may open a private app. Paused apps, static sites (until step 5) and apps on machines whose gateway the server cannot reach go through the API and the Runner's tunnel instead.
- The gateway runs inside the Runner process. A Runner upgrade stops that process, so every app on the machine is away until the new Runner has started, although the app containers keep running.
- The same process holds the Docker socket and does deploys, builds and Actions. All apps on a machine share it for their traffic.
- App networks (#2691) make the gateway the only way to an app. It must join the network of each app.
- An app update already works side by side: the new container starts, is checked, and gets the traffic; then the old one is removed. Apps with `runtime.update: stop-first` are the exception.
- Measured with 0.2.281 (#2735): replacing the Runner takes apps away for about 9 to 13 seconds; replacing the API takes private apps away for about 15 seconds and container apps that are public not at all.

## Decision

One gateway container per machine carries the traffic. The Runner starts, checks and replaces it, but does not have to run for apps to answer.

```mermaid
flowchart LR
    V[Visitor] --> T[Traefik]
    T -->|gateway secret| G[Gateway]
    G --> A1[App 1]
    G --> A2[App 2]
    R[Runner] -->|writes the route file| G
    R -->|Docker| A1
    R -->|Docker| A2
```

| Question | Decision | Reason | Rejected |
|---|---|---|---|
| What runs | The Runner image with the command `gateway`: the existing proxy code and nothing else. | No second image to build, scan and release. | A new image. Traefik as the gateway: the cookie, header and WebSocket rules would have to be written again. |
| Rights | No Docker socket, no Runner key, no app data; read-only, not root, no capabilities, with its own CPU and memory limit. | The part that reads requests from the internet can no longer control Docker. | Keeping it in the Runner. |
| Routes | The Runner writes one file (app, target, host name, port, version) and replaces it in one step. The gateway mounts it read-only, loads each change and answers with the version it uses. | Works while the Runner is away and after a restart of the machine. | A call from the gateway to the Runner for each request or at start. |
| App update | The Runner stops the old container only after the gateway reports the new route version. | Without this wait, requests would still go to a container that is gone. | A fixed waiting time. |
| Gateway update | Side by side, at each Runner upgrade: the new Runner starts a second gateway on another port, connects it to all app networks, checks it, reports its address to the API, waits until Traefik uses it, then lets the old one finish its open connections for up to 10 minutes and removes it. | No gap, and the gateway always has the newest security fixes. | Replacing it only when its code changed: one more version to keep right. |
| When it fails | If the new gateway does not start or answer, the old one stays and Home shows it. If there is none yet, the Runner carries the traffic as today. | An upgrade must never take apps away. | Stopping the upgrade. |
| Apps the gateway does not know | It sends them to the Runner's own gateway, with the secret. | An app without a network of its own has a host port, which can later belong to another app, so it is not in the route file. | Leaving them unavailable. |
| Other machines | The Runner's tunnel keeps using the Runner's own gateway, so a Runner upgrade there still interrupts apps. Step 6 moves the tunnel for app traffic into the gateway. | The machine only makes outgoing connections, as today. | A public entry on each machine: it would need an address, open ports and certificates (owner's decision, 28 December 2026). |

## Rules

- Adding a machine stays one command. It needs no public address, open port, domain or certificate, and works behind a firewall. The Runner starts the gateway by itself; nobody installs or configures it.
- The secret, cookie and header rules of `RunnerGatewayAccess` and `RunnerRuntimeGatewayProxy` move unchanged, with their tests, except for the loopback rule below. An app never receives the secret.
- The secret is sent by the proxy, by the API's gateway check, by the log senders of the server and the Runner, and, new, by the gateway when it sends a request on to the Runner. The Runner's tunnel is let in without it by the Runner's own gateway, because it comes over loopback. The gateway container has no such exception. A Runner without a secret starts no gateway and carries the traffic itself.
- One app cannot reach another through the gateway: a request without the secret is refused, whatever network it comes from. The log route keeps its own check.
- The gateway joins an app's network before the route is written and leaves it after the route is gone.
- The route file holds no secret.
- `docker restart` of the gateway or of the machine needs no Runner to serve again.

## Steps

| Step | Result |
|---|---|
| 1. Measure (#2735, measured) | How long each kind of update interrupts apps today, and what the Runner can carry |
| 2. The updater leaves an unchanged Traefik running (#2736, done) | Public container apps answer during a server update |
| 3. The `gateway` command, the route file and its version, behind a setting that is off | Nothing changes for users |
| 4. The Runner starts and replaces the gateway; on by default (#2771, done) | Public apps answer during a Runner upgrade |
| 5. Static sites go through the gateway (#2772, done) | They no longer go through the API |
| 6. The gateway holds the tunnel for app traffic on other machines | Their apps answer during a Runner upgrade too |
| 7. Two API versions side by side during an update, in a record of its own | Private apps and Studio answer during a server update |

Step 7 needs database changes that the previous version can still work with, so it is decided separately. Until then private apps are away while the API restarts, because Traefik asks it for each visitor, and so are apps on other machines, because their traffic goes through it.

For step 6 the gateway gets a key of its own that can only open the tunnel for this machine, never the Runner's key.

## Not solved here

- A machine that fails takes its apps with it. Running an app on two machines needs a shared database and storage, and most small apps keep their data in a local file.
- Apps that must stop before they start again keep a short gap.
- WebSocket connections that stay open longer than 10 minutes are closed once and must connect again.

## Tests

- Unit tests for the route file (partial write, unknown app, older version) and for the wait before an old container stops.
- With real Docker in CI: requests run without a pause while the Runner is stopped, while the gateway is replaced and while an app is deployed; none fails. A WebSocket stays open while the Runner restarts.
- The isolation checks of #2692 against the gateway: no app reaches another, by address, by name or through the gateway.
- The install check shows the gap of a Runner upgrade next to the numbers of step 1.

## Owner's decisions

Decided on 28 December 2026:

1. Open connections get up to 10 minutes before an old gateway is removed.
2. Static sites go through the gateway (step 5).
3. No public entry on extra machines; adding one stays a single command.
4. This record is approved, after the numbers of #2735.
