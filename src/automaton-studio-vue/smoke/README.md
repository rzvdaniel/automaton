# Studio smoke checks

Read-only browser checks of a deployed Studio, run against the test server after each update (`automaton-verify-release`
skill). They sign in once as the system administrator and once as a regular user, open the main pages,
and save a screenshot of each page in `smoke-results/`. They never create or change anything.

What they cover: the Apps start page; Admin → Users (now People) and the Create with password dialog; Admin → Apps and, when an app exists, its
Permissions tab; Admin → Installation (now Settings → Server settings); dark theme; a direct load of `/apikeys` (#540); a regular user
refused from Admin; no horizontal scroll at phone width.

## Run

On the test server, as `agent`:

```bash
cd src/automaton-studio-vue
npm ci
AUTOMATON_TEST_STUDIO_URL=https://studio.<test domain> \
PLAYWRIGHT_CHROMIUM_EXECUTABLE=$(ls -d ~/.agent-browser/browsers/chrome-*/chrome | tail -1) \
npm run smoke
```

- `AUTOMATON_TEST_STUDIO_URL` is the server's real Studio domain (on the test server
  the server's Studio address from `accounts.env`), not the hand-added `studio.test` alias, which does not get the
  routes added by updates.
- Credentials come from `~/.config/automaton-test/accounts.env` (`AUTOMATON_TEST_ACCOUNTS` overrides the path);
  they are never printed.
- `PLAYWRIGHT_CHROMIUM_EXECUTABLE` reuses agent-browser's Chromium; without it, Playwright needs its own browser
  (`npx playwright install chromium`).
- Run one browser at a time; the test server has little memory.
- A failed sign-in leaves a screenshot that can show the test account's email address; do not attach that one to a PR.
- Branches that need data the server lacks (an app, a project) are reported as `skipped` annotations, not passed.

## Branch checks

`scripts/agent-studio-check.sh [check]` runs a `smoke/checks/*.check.ts` file against this checkout's Studio on loopback, with `/api` proxied to the test server's API from `accounts.env` (any other API host is refused). Screenshots land in `smoke-results/`.

## Company sign-in check

`smoke/checks/company-sign-in.check.ts` (config `smoke/company-sign-in.config.ts`) saves and tests the company sign-in settings as a system administrator, signs an invited person in through an OpenID Connect provider, then stops the provider and signs the administrator in with password and two-factor. Studio, the API and the provider each have their own host name. Everything comes from `AUTOMATON_COMPANY_*` variables (named at the top of the check) and the administrator's `AUTOMATON_TEST_ADMIN_*` login; nothing secret is printed. In CI, `scripts/ci/company-sign-in/run.sh` builds the setup, with the provider in `scripts/ci/company-sign-in/`. It changes settings and two-factor on the server it runs against, so use it only on a test server.
