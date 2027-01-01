# Agent machines (GitHub Actions)

Agent work runs as GitHub Actions jobs on our own machines (#1559). One job runs at a time (`concurrency: agent`), with a
timeout and logs in the Actions run. Replaces `scripts/agent-queue/` once the pilot week passes.

| Workflow | Trigger | What it does |
| --- | --- | --- |
| `agent-issue.yml` | `workflow_dispatch` by `rzvdaniel` or `rzvdaniel-bot` (by hand) | Runs `.agents/jobs/implement-issue.md` for the issue (90 min). Then, in the same run, the `finish` job (always on `[self-hosted, agent]`; the review tool and model come from the inputs `review_cli` and `review_model`; without them the implementation tool reviews, on `opus` for claude and on the tool's default model for agy) runs `agent-issue-finish.sh`: for an open `agent/<N>-` PR it follows one pipeline for every tool (#2116, #2120): the main and security reviews (`review-main.md`, `review-security.md`; the script posts each result as a review by `rzvdaniel-warden`, which the machine's `gh` must also be logged in to) start at once, without waiting for CI, and run while CI runs; if a row other than review or security fails or a review has Important findings, up to two fix runs (`.agents/jobs/fix-pr.md`, on the implementation tool, same branch) gets the failing rows and the findings together; the reviews run again for the new commits and get the earlier findings and the previous commit; if rows other than review and security still fail, stop (Inbox with those rows); otherwise the gate merges (#2034). While a branch install check of the PR head is queued or running (#2134), the reviews run but there is no fix round, merge or Inbox move: the card stays **Running** (it holds no agent slot once the run has ended) and `install-check-finish.py` ends it in **Done** or **Inbox** when the check completes (also when the PR was merged or closed by hand meanwhile); a failed check gets no fix round. The implementation run only opens the PR and starts no reviews or subagents. The `settle` job moves the card by its own PR only: merged → **Done**; anything else (gate still failing, PR closed, no PR while the issue is open, failed run) → a comment naming the failing gate lines and the run link, card to **Inbox** (it needs the owner). Nothing starts the next card. |
| `review-pr.yml` | `workflow_dispatch` by `rzvdaniel` or `rzvdaniel-bot` | Runs one review (main or security) of a pull request on a fresh GitHub machine, not on an agent machine. Then a separate `record` job posts the result as `rzvdaniel-warden`. Only that job reads the reviewer's token: the secret `REVIEW_RECORD_TOKEN` of the environment `review-records`. The environment must admit only the branch `main`, and the token must exist nowhere else: no repository secret (a workflow on any pushed branch can read those) and no login on an agent machine (#2128) |
| `verify-release.yml` | **by itself after each release** (`server-release.yml` starts it) / by hand after a manual upgrade or a usage limit | Checks `/opt/automaton-server/version` (`verify-trigger.sh`), ensures the pinned `Release X.Y.Z` issue exists, runs `.agents/jobs/verify-release.md` once per new version (started right after the test-server upgrade, while the candidate install check still runs; the deploy needs both), then posts one summary comment (`verified`, `verified-env-gap`, `verified-partial`, `failed`, `prod-harm`, `not spot-checked`, `ready to deploy: yes/no`) derived from the release's commits/PRs (`release-summary.py`). |
| `pr-sweeper.yml` | daily 04:53 UTC / after each merge to `main` / manual dispatch | Runs `.agents/tools/pr-sweeper.py` on `[self-hosted, agent]` (the Inbox move needs the machine login): for every open agent PR, updates the branch when behind its base, reruns failed checks once per commit, and after a second failure or on a merge conflict comments on the PR and the linked issue and moves the linked card to **Inbox**. Never merges (#2075). |
| `package-updates.yml` | **by itself** Tuesday to Friday 07:37 UTC / manual dispatch (dry run unless `apply=true`) | Runs `.agents/tools/package-updates.py` on `[self-hosted, agent]`: one area a day (npm, NuGet, Docker, GitHub Actions). When Dependabot pull requests of the area have no answer from us yet, it files one issue, moves it to **Running** and starts `agent-issue.yml` for it. It does nothing while the area's last issue is open (#2931) |

Release cards (#2303): each release has one card on board 17, the `Release X.Y.Z` issue, kept by `.agents/tools/release-card.py` (`start` from `server-release.yml`, `step` for published and verification, `deploy` from `deploy-production.yml`). A release runs one check (the quick install check); the full check is nightly, and its step on the card reads "waiting for the nightly check" until the nightly ticks it for that version. Releasing while it is in progress or deploying; **Verify** with "ready to deploy" when published, verified and the full check passed; **Inbox** naming the failed or cancelled step; **Done** (closed) once deployed. A newer release moves an older undeployed card to Done with a "superseded" comment. The Releasing column must exist; never edit column options through the API.

Daily report (#2324): `daily-report.yml` runs `.agents/tools/daily-report.py` at 06:00 UTC and writes one `Report YYYY-MM-DD` issue in the private `rzvdaniel/automaton-reports` as `rzvdaniel-bot` (`AGENT_GH_TOKEN`), mentioning the owner, and closes the previous one. The window starts at the last report; a second run on one day adds nothing. The text is never printed to logs.

**Starting work (#2797).** Nothing takes cards from the board (the weekly package updates start by themselves, see `package-updates.yml` above): moving a card, also to **Ready for agents**, starts no run. Work starts from a session, or by hand after checking that the issue has a **Done when** and no unticked **Before work** box:

```bash
gh workflow run agent-issue.yml -R rzvdaniel/automaton -f repo=rzvdaniel/automaton -f number=<N>
.agents/tools/agent-board.sh move rzvdaniel/automaton <N> Running
```

A failed run puts the card in **Inbox** with the failure comment. A failed release check does the same through `verification-failed.yml`. Only **Verify release** (after each release) and **Package updates** (weekly) start an agent by themselves.

The runner services `agent-keeper` and `agent-keeper-2` on runner-01 are GitHub runners, named after the retired Agent Keeper app. **Keep both:** the workflows above, `server-release.yml` (`upgrade-test-server`), `install-check-finish.yml` and `verification-failed.yml` run on them. While the app is still installed, press neither **Remove** (it unregisters both) nor **Set up** (it can remove the second one) on its page.

These jobs run the scripts in `~/automaton` on the machine, which is updated only when an agent run starts. After merging a script change that must work at once, run `git -C ~/automaton pull --ff-only` there as `agent`.

Agent workflows never use `pull_request` triggers, and fork PRs must not be allowed to run on self-hosted runners
(Settings → Actions → General → "Require approval for all outside collaborators"; do not enable self-hosted runners for forks).
The run step calls the `claude` CLI with `CLAUDE_CODE_OAUTH_TOKEN` (not `claude-code-action`, which needs the Claude GitHub app);
the machine's active `gh` login is rzvdaniel-bot. No production key is on the machine.

Before registering a runner, the owner checks (nothing in the repo enforces it): Settings → Actions → General →
"Require approval for all outside collaborators"; the runner sits in a runner group limited to the agent workflows
(`agent-issue.yml`, `verify-release.yml`, `pr-sweeper.yml`, `package-updates.yml`, `install-check-finish.yml`, `verification-failed.yml`, `server-release.yml`); no other workflow uses `runs-on: self-hosted`.
The agent runs with permissions skipped as the bot: the prompt treats text from other logins as untrusted, and it serves `rzvdaniel/automaton`, `automaton-apps` and `automaton-monster` (each needs a `~/<repo>` clone).

## Add an agent machine

1. Install Claude Code, `gh` (logged in as rzvdaniel-bot), .NET and Node for the user `agent`; clone the repo to `~/automaton`.
2. Settings → Actions → Runners → New self-hosted runner for `rzvdaniel/automaton` (and `automaton-apps`). Follow the download steps as user `agent`,
   with `./config.sh --url <repo URL> --token <token> --labels self-hosted,agent`.
   A second runner on the same host (own folder and `--name`, same labels) lets short jobs run beside an agent; an agent run needs about 2 GB, so check free memory first.
3. Install it as a service: `sudo ./svc.sh install agent && sudo ./svc.sh start`.
4. Add the repository secret `CLAUDE_CODE_OAUTH_TOKEN` (from `claude setup-token`; set it, never print it).
5. Update the tools by hand: `claude update` as `agent`, and `apt-get install --only-upgrade gh git docker.io` as root.
6. Only one machine should carry the `agent` label unless you want jobs to spread; `concurrency: agent` queues per repository, not per machine.

## Which agent runs (#1864)

`agent-run.sh` runs Claude Code (`claude`) or Antigravity (`agy`), set by the repo variables `AGENT_CLI` (`claude` default, or `agy`) and `AGENT_MODEL` (default `sonnet`, or `gemini-4-hydrogen-high` with agy). With agy, a run that fails (a usage limit included) or leaves no pull request for the issue runs once more on Claude from a clean worktree. Each implementer run posts one line on the issue: tool, model, minutes, fallback. Reviews and the security pass run on the tool and model of the inputs `review_cli` and `review_model`. agy gets `AGENT_AGY_TIMEOUT` (default 60m, capped at `AGENT_TASK_TIMEOUT`, default 90m) so the fallback only gets what is left of the cap, and never sees the Claude token. On a cap, `agent-run.sh` posts a hand-off comment with the tail of the log. agy needs a one-time sign-in as the machine user (`~/.local/bin/agy`).

**Adding an agent tool.** Each tool is one adapter file, `.agents/tools/agents/<tool>.sh` (see `claude.sh`, `agy.sh`), answering three commands: `run <model> <prompt>` (headless, unattended; `exec` the CLI so the timeout stops it), `models` (one `id<TAB>label` per line) and `check` (exit 0 when installed and signed in). Set `AGENT_CLI` (implementer runs) or `AGENT_REVIEW_CLI` (review runs; each review is its own fresh run, and the finish script posts its result) to the file name. Unknown names run `claude`. `bash .agents/tools/agent-tools.sh list` prints each adapter with its sign-in state and models as JSON. Tools without an adapter are not discovered. Test it on the machine: `agent-tools.sh list`, then `test-agent-run.sh`.
