# fail2ban jails

Every server runs three fail2ban jails, installed by `docker/install/fail2ban.sh` (the installer and every update run it): `sshd`, `automaton-scanner` and `automaton-signin`. The two web jails read Traefik's JSON access log and ban into the `DOCKER-USER` chain on the app ports only, so SSH and the host stay reachable. Definitions live in `docker/install/fail2ban/jail.conf.in` (filters in `docker/install/fail2ban/filter.d/`); the thresholds below must match that file (`install-check-fail2ban-test.sh` checks it).

## Thresholds

| Jail | maxretry | findtime (s) | bantime |
| --- | --- | --- | --- |
| automaton-scanner | 20 | 60 | 1h |
| automaton-signin | 10 | 600 | 1h |

First ban lasts 1 hour; `bantime.increment` multiplies repeat bans by 4 up to 1 week.

## Why ordinary users behind a shared address are safe

- `automaton-scanner` counts only 404 answers: junk paths (`.env`, `wp-login`, `phpmyadmin`, `cgi-bin`, `/etc/passwd` and the like) on any host, and 404 bursts on the `studio`, `api` and `store` hosts outside `/api/`, `/hubs/`, `/assets/` and `/.well-known/`. Ordinary browsing, published-app deep links, Studio live connections and uploads never match, and a broken deployment's mass 404s on one asset or API route are excluded by path. 20 such failures in 60 seconds needs a real scanner burst (the ZAP baseline trips it in seconds). The install check exempts its own runner instead of loosening this limit.
- `automaton-signin` counts only failed sign-ins (401 on `POST /api/Account/LoginUser`) and rejected API keys (401, or 429 once the address used up its failures, marked with the `X-Automaton-Auth-Failure` response header). Successful logins, ordinary API calls and the answers of apps never count. 10 failures in 10 minutes stops guessing early; if many users behind one NAT, office or VPN address get banned, add that address to `ignoreip`.

## Never banning an address

Add it to `ignoreip =` in the `[DEFAULT]` section of `/etc/fail2ban/jail.local` and run `sudo fail2ban-client reload`: all three jails extend that value, so the reload carries it into them. Check with `fail2ban-client get <jail> ignoreip`; lift a ban early with `fail2ban-client set <jail> unbanip <ip>`.

The full install check allowlists the CI runner on the throwaway server before every scan (`allowlist_runner` in `scripts/ci/release-install-check.sh`, throwaway servers only, never the test server or production), and destructive check #1761 lifts that entry for its own step to prove both web jails ban and block the runner.
