# Environment (example)

Skills and `AGENTS.md` say "the test server", "production" and "the board" generically. This file names them for one
contributor or team. Copy it to `.agents/environment.md` (not committed: it is in `.gitignore`), fill it in, and keep a
private copy. Never put secret values here: name where they live.

If you have no test server, test locally with the README quickstart or on your own Automaton install, and say in the PR
that the end-to-end check runs after release on a maintainer's test server.

## Test server
- Studio: `https://studio.<test-domain>`; API: `https://api.<test-domain>`.
- SSH: `ssh <alias>` (root) and, if agents run there, `ssh <alias>-agent` (the unprivileged user agents use).
- Test logins: `<path to accounts.env>` (keys in `.agents/skills/automaton-verify-release/SKILL.md`). Read values
  literally; never `source` it; never print it.
- Mail catcher (Mailpit) container and how to reach its API, if any.
- Browser: `agent-browser` (install once for the agent user, e.g. `npm i -g agent-browser && agent-browser install`; headless, no display needed). Sign-in helper: `.agents/tools/studio-login.sh`.

### Setting up a new test server
- [ ] `accounts.env` (mode 600) with `AUTOMATON_TEST_STUDIO_URL`, `AUTOMATON_TEST_API_URL`, optional `AUTOMATON_TEST_WEBSITE_URL`, and the admin and test-user accounts.
- [ ] The CLI profile for the agent user, signed in against this server.
- [ ] Headless browser for the agent user (`agent-browser install`; Chromium under `~/.agent-browser/browsers`).
- [ ] `sudo` rules for the agent user (update script, website deploy); nothing broader.
- [ ] The agent runner services, running as the agent user (`docs/maintainers/agent-machines.md`).
- [ ] Try `scripts/agent-studio-check.sh` once.

## Production
- Who may change it, and what is pre-approved (for example releases and updates of verified work).
- SSH alias and API, Studio, store and website addresses.

## Fresh-install test servers
- Server, SSH access and the DNS zone used for from-scratch install tests. Use a fresh base name per install (Let's
  Encrypt issues only 5 certificates a week for the same set of names).

## Boards
- GitHub project boards, their numbers and fields, and which parent issue each kind of work goes under. Contributors
  without board access skip this: file the issue and the maintainers place it.

## Agents
- Which agents run where (for example a headless agent on the test server), how to start them and where their logs are.
