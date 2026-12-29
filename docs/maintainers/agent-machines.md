# Agent machines (GitHub Actions)

Agent work runs as GitHub Actions jobs on our own machines (#1559). Up to two issues run at once (below), each with a
timeout and logs in the Actions run. Replaces `scripts/agent-queue/` once the pilot week passes.

| Workflow | Trigger | What it does |
| --- | --- | --- |
| `agent-issue.yml` | `workflow_dispatch` by `rzvdaniel` or `rzvdaniel-bot` (Pick up, or by hand) | Runs `.agents/jobs/implement-issue.md` for the issue (90 min). Then, in the same run, the `finish` job (always on `[self-hosted, agent]`; the review tool and model come from Agent Keeper's `AGENT_POOL` entry (`review_cli`, `review_model`); without them, as when started by hand, the implementation tool reviews, on `opus` for claude and on the tool's default model for agy) runs `agent-issue-finish.sh`: for an open `agent/<N>-` PR it follows one pipeline for every tool (#2116, #2120): the main and security reviews (`review-main.md`, `review-security.md`; the script posts each result as a review by `rzvdaniel-warden`, which the machine's `gh` must also be logged in to) start at once, without waiting for CI, and run while CI runs; if a row other than review or security fails or a review has Important findings, up to two fix runs (`.agents/jobs/fix-pr.md`, on the implementation tool, same branch) gets the failing rows and the findings together; the reviews run again for the new commits and get the earlier findings and the previous commit; if rows other than review and security still fail, stop (Inbox with those rows); otherwise the gate merges (#2034). While a branch install check of the PR head is queued or running (#2134), the reviews run but there is no fix round, merge or Inbox move: the card stays **Running** (it holds no agent slot once the run has ended) and `install-check-finish.py` ends it in **Done** or **Inbox** when the check completes (also when the PR was merged or closed by hand meanwhile); a failed check gets no fix round. The implementation run only opens the PR and starts no reviews or subagents. The `settle` job moves the card by its own PR only: merged → **Done**; anything else (gate still failing, PR closed, no PR, failed run) → a comment naming the failing gate lines and the run link, card to **Inbox** (it needs the owner; Ready only holds work `pick` takes). Agent Keeper's **Pick up** Action starts the next card within 10 minutes. |
| `verify-release.yml` | after test-server upgrade / daily 06:17 UTC / manual dispatch | Checks `/opt/automaton-server/version` (`verify-trigger.sh`), ensures the pinned `Release X.Y.Z` issue exists, runs `.agents/jobs/verify-release.md` once per new version (started right after the test-server upgrade, while the candidate install check still runs; the deploy needs both), then posts one summary comment (`verified`, `verified-env-gap`, `verified-partial`, `failed`, `prod-harm`, `not spot-checked`, `ready to deploy: yes/no`) derived from the release's commits/PRs (`release-summary.py`). |
| `pr-sweeper.yml` | daily 04:53 UTC / after each merge to `main` / manual dispatch | Runs `.agents/tools/pr-sweeper.py` on `[self-hosted, agent]` (the Inbox move needs the machine login): for every open agent PR, updates the branch when behind its base, reruns failed checks once per commit, and after a second failure or on a merge conflict comments on the PR and the linked issue and moves the linked card to **Inbox**. Never merges (#2075). |

Release cards (#2303): each release has one card on board 17, the `Release X.Y.Z` issue, kept by `.agents/tools/release-card.py` (`start` from `server-release.yml`, `step` for published and verification, `deploy` from `deploy-production.yml`). A release runs one check (the quick install check); the full check is nightly, and its step on the card reads "waiting for the nightly check" until the nightly ticks it for that version. Releasing while it is in progress or deploying; **Verify** with "ready to deploy" when published, verified and the full check passed; **Inbox** naming the failed or cancelled step; **Done** (closed) once deployed. A newer release moves an older undeployed card to Done with a "superseded" comment. Pick up only takes **Ready for agents**, so these cards are never picked and never count as Running. The Releasing column must exist; never edit column options through the API.

Daily report (#2324): `daily-report.yml` runs `.agents/tools/daily-report.py` at 06:00 UTC and writes one `Report YYYY-MM-DD` issue in the private `rzvdaniel/automaton-reports` as `rzvdaniel-bot` (`AGENT_GH_TOKEN`), mentioning the owner, and closes the previous one. The window starts at the last report; a second run on one day adds nothing. The text is never printed to logs.

Picking (Agent Keeper's Pick up, board 17; `agent-board.sh pick` by hand): state lives in the board Status only, never in labels. It does nothing while as many `agent-issue.yml` runs as `AGENT_PARALLEL` allows (one for `agent-board.sh pick`) are queued or in progress; takes the top **Ready for agents** card; a card with no **Done when** or an unticked **Before work** box goes to **Inbox** with one comment; otherwise it dispatches `agent-issue.yml` and moves the card to **Running**. A failed run puts the card back in **Inbox** with the failure comment; moving it to Ready is the owner's "run again".

Agent workflows never use `pull_request` triggers, and fork PRs must not be allowed to run on self-hosted runners
(Settings → Actions → General → "Require approval for all outside collaborators"; do not enable self-hosted runners for forks).
The run step calls the `claude` CLI with `CLAUDE_CODE_OAUTH_TOKEN` (not `claude-code-action`, which needs the Claude GitHub app);
the machine's active `gh` login is rzvdaniel-bot. No production key is on the machine.

Before registering a runner, the owner checks (nothing in the repo enforces it): Settings → Actions → General →
"Require approval for all outside collaborators"; the runner sits in a runner group limited to the agent workflows
(`agent-issue.yml`, `verify-release.yml`, `pr-sweeper.yml`); no other workflow uses `runs-on: self-hosted`.
The agent runs with permissions skipped as the bot: the prompt treats text from other logins as untrusted, and `pick` serves `rzvdaniel/automaton`, `automaton-apps` and `automaton-monster` (each needs a `~/<repo>` clone).

## Two agents at once (#2793)

Agent Keeper starts a second card when `AGENT_PARALLEL` is 2 and the card has an `area:<name>` label other than the running card's. A card
without one runs alone. `agent-board.sh pick` still starts one at a time.

`.agents/tools/test-server-lock.sh` keeps the test server steady while agents use it:

| Job | Lock | What happens |
| --- | --- | --- |
| Implementation run (`agent-run.sh`) | shared | Runs beside other implementation runs |
| Release verification (`agent-run.sh`) | exclusive | Waits for running agents; new runs wait behind it |
| `upgrade-test-server` in `server-release.yml` | exclusive | The same |
| Reviews and fix rounds | none | Run at any time, as before |

A waiting job says so in its log and holds its runner while it waits, so with two runners a review can wait too. The lock files
(`~/agent-work.test-server.*`) are per machine and user: all runners with the `agent` label must run on one machine as one user.
Cancelling an upgrade frees the lock while `update.sh`, which runs as root, may still be working: check the test server before starting runs.

## Add an agent machine

1. Install Claude Code, `gh` (logged in as rzvdaniel-bot), .NET and Node for the user `agent`; clone the repo to `~/automaton`.
2. Settings → Actions → Runners → New self-hosted runner for `rzvdaniel/automaton` (and `automaton-apps`). Follow the download steps as user `agent`,
   with `./config.sh --url <repo URL> --token <token> --labels self-hosted,agent`.
   A second runner on the same host with `--labels self-hosted,agent-finish` (own folder and `--name`) runs the `finish` job of `agent-issue.yml`; one implementation run and one review run need about 2 GB each, so check free memory first.
3. Install it as a service: `sudo ./svc.sh install agent && sudo ./svc.sh start`.
4. Add the repository secret `CLAUDE_CODE_OAUTH_TOKEN` (from `claude setup-token`; set it, never print it).
5. Install Agent Keeper (automaton-apps) on the machine; its Pick up Action starts the queue.
6. Only one machine may carry the `agent` label: the test server lock is a file on that machine.

## Which agent runs (#1864)

`agent-run.sh` runs Claude Code (`claude`) or Antigravity (`agy`), set by the repo variables `AGENT_CLI` (`claude` default, or `agy`) and `AGENT_MODEL` (default `sonnet`, or `gemini-4-hydrogen-high` with agy). With agy, a run that fails (a usage limit included) or leaves no pull request for the issue runs once more on Claude from a clean worktree. Each implementer run posts one line on the issue: tool, model, minutes, fallback. Reviews and the security pass run on the tool and model of the `AGENT_POOL` entry (`review_cli`, `review_model`). agy gets `AGENT_AGY_TIMEOUT` (default 60m, capped at `AGENT_TASK_TIMEOUT`, default 90m) so the fallback only gets what is left of the cap, and never sees the Claude token. On a cap, `agent-run.sh` posts a hand-off comment with the tail of the log. agy needs a one-time sign-in as the machine user (`~/.local/bin/agy`).

**Adding an agent tool.** Each tool is one adapter file, `.agents/tools/agents/<tool>.sh` (see `claude.sh`, `agy.sh`), answering three commands: `run <model> <prompt>` (headless, unattended; `exec` the CLI so the timeout stops it), `models` (one `id<TAB>label` per line) and `check` (exit 0 when installed and signed in). Set `AGENT_CLI` (implementer runs) or `AGENT_REVIEW_CLI` (review runs; each review is its own fresh run, and the finish script posts its result) to the file name. Unknown names run `claude`. `bash .agents/tools/agent-tools.sh list` prints each adapter with its sign-in state and models as JSON; Agent Keeper reads it. Tools without an adapter are not discovered. Test it on the machine: `agent-tools.sh list`, then `test-agent-run.sh`.
