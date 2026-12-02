# Agent machines (GitHub Actions)

Agent work runs as GitHub Actions jobs on our own machines (#1559). One job runs at a time (`concurrency: agent`), with a
timeout and logs in the Actions run. Replaces `scripts/agent-queue/` once the pilot week passes.

| Workflow | Trigger | What it does |
| --- | --- | --- |
| `agent-issue.yml` | `workflow_dispatch` by `rzvdaniel` or `rzvdaniel-bot` (Pick up, or by hand) | Runs `.agents/jobs/implement-issue.md` for the issue (90 min). Then, in the same run, the `finish` job (always on `[self-hosted, agent]`; the review tool and model come from Agent Keeper's `AGENT_POOL` entry (`review_cli`, `review_model`), or the implementation tool and model when started by hand without them) runs `agent-issue-finish.sh`: if an open `agent/<N>-` PR lacks only the main review and/or security pass, it runs `.agents/jobs/finish-pr.md` (60 min), and the gate merges (#2034). The `settle` job moves the card by its own PR only: merged → **Done**; anything else (gate still failing, PR closed, no PR, failed run) → a comment naming the failing gate lines and the run link, card to **Inbox** (it needs the owner; Ready only holds work `pick` takes). Agent Keeper's **Pick up** Action starts the next card within 10 minutes. |
| `verify-release.yml` | after test-server upgrade / daily 06:17 UTC / manual dispatch | Checks `/opt/automaton-server/version` (`verify-trigger.sh`), ensures the pinned `Release X.Y.Z` issue exists, runs `.agents/jobs/verify-release.md` once per new version (started right after the test-server upgrade, while the candidate install check still runs; the deploy needs both), then posts one summary comment (`verified`, `verified-env-gap`, `verified-partial`, `failed`, `not spot-checked`, `ready to deploy: yes/no`) derived from the release's commits/PRs (`release-summary.py`). |
| `agent-pr-review.yml` | `pull_request` opened/reopened/ready_for_review by an agent login (dependabot only when the gate fails solely on a missing review) | The `queue` job (GitHub-hosted, API-only) dispatches the `review` job on `[self-hosted, agent]`, which posts the main review and then the separate security pass from a different login (high tier only; a medium review carries its own Security section). Never merges. `agent-issue-finish.sh` waits for an in-flight review run instead of starting a second set of reviewers (#2069). |
| `auto-release.yml` | 06:00 and 14:00 UTC / manual dispatch | Checks `.agents/tools/auto-release.py`: when unreleased merged PRs wait on `main`, `main` is green, the install check on `main` passed, no release/upgrade/Verify run is active (including an unverified installed test-server version), and today's cadence (`RELEASE_CADENCE`, default `2`) has room, dispatches `server-release.yml` with the next patch version. |

Picking (Agent Keeper's Pick up, board 17; `agent-board.sh pick` by hand): state lives in the board Status only, never in labels. It does nothing while an `agent-issue.yml` run is queued or in progress; takes the top **Ready for agents** card; a card with no **Done when** or an unticked **Before work** box goes to **Inbox** with one comment; otherwise it dispatches `agent-issue.yml` and moves the card to **Running**. A failed run puts the card back in **Inbox** with the failure comment; moving it to Ready is the owner's "run again".

Pull-request code never runs on self-hosted runners: only `agent-pr-review.yml` uses a `pull_request` trigger, and only its GitHub-hosted `queue` job (API reads plus one dispatch of the default branch's file; fork PRs get a read-only token and queue nothing). Fork PRs must not be allowed to run on self-hosted runners
(Settings → Actions → General → "Require approval for all outside collaborators"; do not enable self-hosted runners for forks).
The run step calls the `claude` CLI with `CLAUDE_CODE_OAUTH_TOKEN` (not `claude-code-action`, which needs the Claude GitHub app);
the machine's `gh` login is rzvdaniel-bot. No production key is on the machine.

Before registering a runner, the owner checks (nothing in the repo enforces it): Settings → Actions → General →
"Require approval for all outside collaborators"; the runner sits in a runner group limited to the agent workflows
(`agent-issue.yml`, `agent-pr-review.yml`, `verify-release.yml`, `auto-release.yml`); no other workflow uses `runs-on: self-hosted`.
The agent runs with permissions skipped as the bot: the prompt treats text from other logins as untrusted, and `pick` serves `rzvdaniel/automaton`, `automaton-apps` and `automaton-monster` (each needs a `~/<repo>` clone).

## Add an agent machine

1. Install Claude Code, `gh` (logged in as rzvdaniel-bot), .NET and Node for the user `agent`; clone the repo to `~/automaton`.
2. Settings → Actions → Runners → New self-hosted runner for `rzvdaniel/automaton` (and `automaton-apps`). Follow the download steps as user `agent`,
   with `./config.sh --url <repo URL> --token <token> --labels self-hosted,agent`.
   A second runner on the same host with `--labels self-hosted,agent-finish` (own folder and `--name`) runs the `finish` job of `agent-issue.yml`; one implementation run and one review run need about 2 GB each, so check free memory first.
3. Install it as a service: `sudo ./svc.sh install agent && sudo ./svc.sh start`.
4. Add the repository secret `CLAUDE_CODE_OAUTH_TOKEN` (from `claude setup-token`; set it, never print it).
5. Install Agent Keeper (automaton-apps) on the machine; its Pick up Action starts the queue.
6. Only one machine should carry the `agent` label unless you want jobs to spread; `concurrency: agent` queues per repository, not per machine.

## Which agent runs (#1864)

`agent-run.sh` runs Claude Code (`claude`) or Antigravity (`agy`), set by the repo variables `AGENT_CLI` (`claude` default, or `agy`) and `AGENT_MODEL` (default `sonnet`, or `gemini-4-hydrogen-high` with agy). With agy, a run that fails (a usage limit included) or leaves no pull request for the issue runs once more on Claude from a clean worktree. Each implementer run posts one line on the issue: tool, model, minutes, fallback. Reviews and the security pass run on the tool and model of the `AGENT_POOL` entry (`review_cli`, `review_model`), because they start `automaton-reviewer` subagents. agy gets `AGENT_AGY_TIMEOUT` (default 60m, capped at `AGENT_TASK_TIMEOUT`, default 90m) so the fallback only gets what is left of the cap, and never sees the Claude token. On a cap, `agent-run.sh` posts a hand-off comment with the tail of the log. agy needs a one-time sign-in as the machine user (`~/.local/bin/agy`).

**Muse Code (`muse`, Meta).** Treated like agy: `AGENT_CLI=muse` (default model `muse-spark-1.3`; `muse exec --list-models` has the others), `AGENT_EFFORT` low, medium or high becomes `--reasoning-effort`, its own cap `AGENT_MUSE_TIMEOUT` (default 60m), a Claude rerun after a failed run, the skip-reviews note (reviews are fresh runs with the runner's other logins), and it never sees the Claude token. a model id `<model>-contributor` (`muse-spark-1.3-contributor`, `muse-spark-1.2-contributor`; `--list-models` hides them) runs `--model <model> --contributor-mode on`, any other id `--contributor-mode off`. `--trust-workspace` stays off: it loads the checkout's `.mcp.json` and enables subagents. Install it as the machine user with Meta's installer (it puts `~/.local/bin/muse`), then the owner runs `muse login` once; `muse usage` shows the window and weekly quota. Ubuntu 24.04 blocks the bubblewrap sandbox Muse uses for shell commands ("bubblewrap loopback setup not permitted"), so `/etc/apparmor.d/muse` allows user namespaces for it, loaded with `sudo apparmor_parser -r /etc/apparmor.d/muse` (Agent Keeper's Set up writes it when `AGENT_POOL` has `muse`):

```
abi <abi/4.0>,
include <tunables/global>
profile muse /home/agent/.local/bin/muse-bin-* flags=(unconfined) {
  userns,
  include if exists <local/muse>
}
```

**Adding an agent tool.** Each tool is one adapter file, `.agents/tools/agents/<tool>.sh` (see `claude.sh`, `agy.sh`, `muse.sh`), answering three commands: `run <model> <prompt>` (headless, unattended; `exec` the CLI so the timeout stops it), `models` (one `id<TAB>label` per line) and `check` (exit 0 when installed and signed in). Set `AGENT_CLI` (implementer runs) or `AGENT_REVIEW_CLI` (finish-pr reviews; a tool that cannot start subagents, agy or muse, posts each review as its own fresh run) to the file name. Unknown names run `claude`. `bash .agents/tools/agent-tools.sh list` prints each adapter with its sign-in state and models as JSON; Agent Keeper reads it. Tools without an adapter are not discovered. Test it on the machine: `agent-tools.sh list`, then `test-agent-run.sh`.
