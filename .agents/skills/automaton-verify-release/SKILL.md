---
name: automaton-verify-release
description: Use to check a release on the test server before production - install check, upgrade, smoke check and 1-5 spot-checks - and to close released issues. Also holds the test accounts, browser checks and proof format.
license: Apache-2.0
---

# Automaton verify release

Verification checks a **release**, not each issue again. Each issue is proved before merge: its PR's **How verified**
has a proof line for every **Done when** item (`automaton-implement-issue`). The release check proves that the
release as a whole works on a real server, so it can go to production.

## Where to test

All end-to-end checks run on the test server named in `.agents/environment.md`; the exact URLs are in `accounts.env` below.
An agent running on that machine is already on the test server. Never test on production, and never use a local stack in place of the end-to-end check.

The test server is shared. Only one agent at a time releases and upgrades it.

## The release check

1. **Install check** passes for the release. It runs on a throwaway server in CI beside this check, not before it: the release is only a candidate image (`server-vX.Y.Z-candidate`) until the install check passes, and the test server installs that candidate at once (#1906). Do not wait for the install check before steps 2 and 3. The deploy needs both results (the install check passed and this check's summary says ready to deploy: yes); `deploy-production.yml` refuses otherwise. The install check covers upgrade, fresh install, restore, CLI, Runner, hello app, external scans, and the Playwright Studio smoke check (`npm run smoke` on both upgraded and fresh installs, with screenshots uploaded as an artifact).
2. **Upgrade** the test server from the previous release; health, version and Runners are up.
3. **Spot-checks** (1 spot-check per 5 issues in the release, rounded up, at least 1 and at most 5): the riskiest issues in the release (Runner, migrations, auth, install or update scripts first,
   otherwise picked at random). Each gets its **Done when** run in full and a proof (`proof.py`). The agent run does only the spot-checks (plus the full check of any issue whose PR lacks a proof line); it does not re-run the Studio smoke check unless the install check did not cover it.

Nothing else is re-checked. A merged PR without a proof line for a **Done when** item is a finding on the PR (the
merge gate should have refused it), checked in full here.

**Result:** one comment on the release summary issue: pass, or the findings. Pass means verification is done; the release may go to
production (owner says "deploy") once the install check has passed too. A spot-check that fails gets `verification-failed` on its issue; reopen the issue or file a fix-forward
issue in Inbox, and add `prod-harm` only when it would harm production (data loss, security, users
locked out, a broken upgrade). Only `prod-harm` blocks the deploy. Anything else ships and is fixed in the next release.
An install-check failure the previous release also had is not a regression: it does not block the deploy and becomes an issue.

Risky changes (Runner, migrations, install or update scripts) get a release of their own, so a failure points at one change.

## Release

After the merge, wait for the `Runner image` and `Build production images` workflows on `main` to succeed; a release
pins the Runner image that exists at that moment. Then run `gh workflow run server-release.yml -f version=<next>` and
wait for it; its `cli` job also waits for `Pack CLI and Runner` when the CLI changed. Until NuGet indexes it, run the CLI
from `src/Automaton.Cli`.

## Upgrade the test server

Run `sudo bash /opt/automaton-server/update.sh --version server-v<next>` (without `--version` it may install the
previous release) and check `/opt/automaton-server/version`. When the Runner image changed, upgrade the Runners with
the command Studio shows under **Runners → Upgrade runner**.

## Automatic start

The `Verify release` workflow (`.github/workflows/verify-release.yml`) starts right after a release upgrades the test
server (by itself; after a manual or missed upgrade, or when a usage limit stopped it, run `gh workflow run verify-release.yml`), ensures the pinned `"Release X.Y.Z"` issue exists, runs the release check (`.agents/jobs/verify-release.md`) once per new version, and posts one summary comment (`verified`, `verified-env-gap`, `verified-partial`, `failed`, `prod-harm`, `not spot-checked`, `ready to deploy: yes/no`) derived from the release's commits/PRs via `.agents/tools/release-summary.py`. After a failed run delete the state file
(`~/.local/state/automaton/verified-version`) and run `gh workflow run verify-release.yml`.

## Test accounts

Credentials sit outside the repository in an `accounts.env` file (mode 600) at the path `.agents/environment.md` names:

| Key | Meaning |
| --- | --- |
| `AUTOMATON_TEST_STUDIO_URL`, `AUTOMATON_TEST_API_URL` | Test server addresses |
| `AUTOMATON_TEST_ADMIN_EMAIL` / `_PASSWORD` | System administrator |
| `AUTOMATON_TEST_USER_EMAIL` / `_PASSWORD` | Regular user 1 |
| `AUTOMATON_TEST_USER2_EMAIL` / `_PASSWORD` | Regular user 2 |
| `AUTOMATON_TEST_PLAINADMIN_EMAIL` / `_PASSWORD` | Plain Admin (not SysAdmin), when one was created |

Log in with `POST api/Account/LoginUser` (`{email, password}` → `accessToken`). Logins are rate limited (5 a minute
per IP, 10 per 15 minutes per account): reuse tokens, and on 429 wait for `Retry-After`. For CLI work create an API
key with `POST api/ApiKeys`, pass it with `AUTOMATON_SERVER` and `AUTOMATON_API_KEY`, keep it in a file, and delete it
afterwards.

New accounts are created by the system administrator in **People → Invite people** (or **Create with password**) or `POST api/admin/users`, with
`"mustChangePassword": false`; add `"administrator": true` for a plain Admin and store its password in the
credentials file. On the test server agents act fully as the administrator (approve permissions, add users, change
settings) and report what they did.

New regular users have no Runner. To test as a regular user, put the app in a project that has a Runner, or deploy as
the administrator and use the regular user for the access checks.

## Test inbox (emails)

Studio on the test server sends all mail to a catch-all [Mailpit](https://mailpit.axllent.com) container
(`automaton-test-mailpit`, SMTP `automaton-test-mailpit:1025` on the `automaton-server_default` network, Studio's SMTP
settings point at it). No mail leaves the server, so invite, reset and alert emails for `e2e-` users never reach a real
inbox. Use `@example.test` addresses. The API is bound to the server's localhost only; on the test server:

```bash
curl -s localhost:8025/api/v1/messages                     # list: .messages[] {ID, Subject, To, Created}
curl -s localhost:8025/api/v1/message/<ID>                 # one mail: .Text, .HTML
curl -s "localhost:8025/api/v1/search?query=to:e2e-x@example.test"
curl -s -X DELETE localhost:8025/api/v1/messages           # empty the inbox
```

From another machine use `ssh -L 8025:localhost:8025 <test-server>`; the UI is then at `http://localhost:8025`.
Quote the mail (subject, recipient, link) in the proof, but not one-time links or passwords. If the container is gone, recreate it:
`docker run -d --name automaton-test-mailpit --restart unless-stopped --network automaton-server_default -p 127.0.0.1:8025:8025 -e MP_SMTP_AUTH_ACCEPT_ANY=1 -e MP_SMTP_AUTH_ALLOW_INSECURE=1 axllent/mailpit`,
then in Admin → Settings → SMTP (or `PUT api/admin/installation/smtp`) set host `automaton-test-mailpit`, port 1025, SSL off,
any account and password. Test server only; never point production at it.

## Verify as real users

Against the test server API, the CLI and Studio, check:

- the happy path of the change;
- each role boundary: a regular user and a stranger are refused, a plain Admin versus a SysAdmin;
- the error messages a person will see.

**UI checks run in a real headless browser: `agent-browser`** (Vercel Labs, version 0.41.1 at `/usr/local/bin/agent-browser` on
the test server, runs headless as user `agent`, no display). A "Check after release" step about clicks, Ctrl+click, dragging,
focus or waiting for a session to end is not "verified-partial": run it. See the studio-design skill, "Browser
automation", for the commands. On the test server:

- Sign in with `AUTOMATON_TEST_STUDIO_URL=<Studio URL from accounts.env> .agents/tools/studio-login.sh <session> [admin|user]`
  (reads `accounts.env` literally, never prints it; use `--session <e2e-issue>` so parallel checks do not share a browser).
- Real pointer input: `mouse move X Y`, `mouse down`, `mouse up` (find a point with `eval` and `document.elementFromPoint`
  so the click lands on the panel, not a button); Ctrl+click is `keydown Control`, the same three mouse steps, `keyup Control`,
  then `tab list` to see the new tab. `click @ref --new-tab` only opens the link and is not a Ctrl+click.
- A wait (a session ending, a refresh) is a loop of `sleep` and `screenshot` in the foreground; a second tab in the same
  session is "another tab" (`tab new <url>`, `tab t1`). Run long waits with a command timeout under 10 minutes per call.
- Take one viewport `screenshot` per check as proof (named `e2e-<issue>-<step>.png`), look at it once, and put it in the proof page.
- Close the session when done (`agent-browser --session <name> close`); one browser at a time, the server has little memory.

Check pages with `agent-browser`, following the studio-design visual checklist. When the change is a Studio
action (a button, a form), do it by clicking in Studio with `agent-browser`, not through the API. Record what passed
and what you could not check.

Proof on the issue: GitHub shows artifacts on issues, not on pull requests. Write the proof as one HTML page and
publish it on the **issue** the PR closes with the helper, then comment its link on the PR:

```bash
python3 .agents/skills/automaton-verify-release/proof.py <issue> proof.html
```

The default repo is `rzvdaniel/automaton`. For an issue in another repo (for example `automaton-apps`) add
`--repo rzvdaniel/automaton-apps`, and check the issue is open in that repo first: a same-numbered issue in the
wrong repo gets the proof and loses any earlier one.

The page lists each done criterion from the issue, the evidence for it (the command and what came back, or a
screenshot) and pass, fail or not checked with the reason. Keep it plain: one `<table>` (criterion, result,
evidence), inline `<style>` only, no scripts. Running `proof.py` again replaces the issue's `proof`.

Then label the issue (see Labels below) and swap the label when a fix-forward release passes its re-check.

Proof cost: viewing an image costs about 1,500 tokens and stays in your context. Use text proofs (status code,
response body, page text) for functional checks and screenshots only for visual changes. Capture the viewport, not
the full page, unless the whole layout is the point. Look at each screenshot once to confirm it shows the right
thing, then post it.

Screenshots go in the proof itself: save them next to the page and reference them as `<img src="shots/name.png"
alt="...">`; `proof.py` shrinks each to a small WebP and embeds it (needs Pillow), so it shows right in the issue
with no other hosting. Keep the page under 1 MB (a handful of viewport shots). Nothing goes to a git branch.
The repository is public: use only `e2e-` test data and no passwords, tokens or keys in the shot.

After every test-server upgrade, also run the Studio smoke checks (`src/automaton-studio-vue/smoke/README.md`:
`npm run smoke` with `AUTOMATON_TEST_STUDIO_URL` set to the server's real Studio domain). They are read-only,
sign in as the administrator and a regular user, and leave a screenshot of each page in `smoke-results/`; put the
ones your change affects in the proof. A failure is a finding to fix or report, not something to skip.

Name everything you create `e2e-<issue>-...` (apps, projects, API keys), so agents checking different issues do not
collide. Remove it when done: `python .agents/tools/test-server-cleanup.py --issue <N>` lists it, `--apply` removes it (never `--all`: another agent may be testing). Test
accounts stay. A nightly timer removes `e2e-` items older than a day.

## Follow the docs

Run each "Check after release" step by following the user docs page the PR's `Docs:` line names
(`src/automaton-vue/docs`, as published for the released version), not from memory of the change. Before labelling
`verified`, confirm the page matches what you saw (commands, output, labels, steps). A mismatch is
`verification-failed` plus a docs fix, even when the feature works.

On a release that changes the CLI or Studio, also walk every page under `src/automaton-vue/docs` that mentions the
changed commands or labels on the test server, and list each mismatch as a docs fix (the `Docs check` workflow warns
on pull requests that change `src/Automaton.Cli` or `src/automaton-studio-vue` without a docs change).

## Website pages

The release's `upgrade-test-server` job builds the website from the released commit and serves it at
the test server's website address (`AUTOMATON_WEBSITE_SITE_URL` in the server's `.env`, or `AUTOMATON_TEST_WEBSITE_URL` in `accounts.env`). For an issue that changes `src/automaton-vue`, open its pages there (not on
`automaton.monster`), compare them with the issue's mock, and attach desktop and phone width screenshots.
Once that site answers (`curl -s -o /dev/null -w '%{http_code}' <website address>/catalog` is 200), "env gap" is not a valid result for website pages. While it does not answer (the job log shows the skipped website step), report the missing test-server website on #2056 and use `verified-env-gap` naming it.

## Labels and closing

- Spot-checked issues get `verified`, `verified-env-gap` (only items the test server cannot show; never website pages once the test server serves them, see Website pages; the proof names
  what is missing) or `verification-failed`. Other issues get no label: their PR proof is the verification.
- `verification-failed`: comment the findings and move the card to `Inbox`
  (the label does it and comments that nothing starts by itself (#2797); if the label is already on the issue, run `python3 .agents/tools/return-failed-verification.py <owner/repo> <number>`). Add `prod-harm`
  only when the failure would harm production (data loss, security, users locked out, a broken upgrade);
  other failures reopen the issue or get a fix-forward issue without `prod-harm` and do not block the deploy.
- A spot-check that passes on an issue still labelled `verification-failed` removes that label when it adds `verified` (#2317).
- **Closing:** issues close at merge (`Closes #N`). A `verification-failed` spot-check reopens its issue and moves it to
  `Inbox`. The release summary issue lists what each deploy shipped.

## Production

Only when the task asks for it. Say in the issue or conversation what will change before doing it (wait for an answer
only if it deletes data, grants administrator rights or locks people out), take a backup before anything disruptive,
follow the production skills, check the public URLs afterwards and report what was done.
