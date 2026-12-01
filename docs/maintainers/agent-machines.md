# Agent machines (GitHub Actions)

Agent work runs as GitHub Actions jobs on our own machines (#1559). One job runs at a time (`concurrency: agent`), with a
timeout and logs in the Actions run. Replaces `scripts/agent-queue/` once the pilot week passes.

| Workflow | Trigger | What it does |
| --- | --- | --- |
| `agent-issue.yml` | `workflow_dispatch` by `rzvdaniel` or `rzvdaniel-bot` (Pick up, or by hand) | Runs `.agents/jobs/implement-issue.md` for the issue (90 min). Then it starts `agent-finish-pr.yml`, by default on a GitHub-hosted `ubuntu-latest` runner (secrets `AGENT_GH_TOKEN` and `AGENT_WARDEN_GH_TOKEN` give the two reviewer logins; `AGENT_FINISH_RUNNER` overrides; `AGENT_REVIEW_CLI=agy` needs a self-hosted one), so the next card can start at once: if an open PR of the issue lacks only the main review and/or security pass, `agent-finish-pr.sh` runs `.agents/jobs/finish-pr.md` (60 min): reviewers post with the runner's other logins and the gate merges. The prepare step accepts only `rzvdaniel/automaton` and `rzvdaniel/automaton-apps` (`repo not allowed` otherwise) and installs the exact Claude Code version of repo variable `AGENT_CLAUDE_CODE_VERSION` (default pinned in the workflow; bump it on purpose). Success: card to **Verify**. Failure or timeout: a comment with the run link, card to **Inbox** (it needs the owner; Ready only holds work `pick` takes). Agent Keeper's **Pick up** Action starts the next card within 10 minutes. |
| `verify-release.yml` | after test-server upgrade / daily 06:17 UTC / manual dispatch | Checks `/opt/automaton-server/version` (`verify-trigger.sh`), ensures the pinned `Release X.Y.Z` issue exists, runs `.agents/jobs/verify-release.md` once per new version (started right after the test-server upgrade, while the candidate install check still runs; the deploy needs both), then posts one summary comment (`verified`, `verified-env-gap`, `verified-partial`, `failed`, `not spot-checked`, `ready to deploy: yes/no`) derived from the release's commits/PRs (`release-summary.py`). |
| `auto-release.yml` | 06:00 and 14:00 UTC / manual dispatch | Checks `.agents/tools/auto-release.py`: when unreleased merged PRs wait on `main`, `main` is green, the install check on `main` passed, no release/upgrade/Verify run is active (including an unverified installed test-server version), and today's cadence (`RELEASE_CADENCE`, default `2`) has room, dispatches `server-release.yml` with the next patch version. |

Picking (Agent Keeper's Pick up, board 17; `agent-board.sh pick` by hand): state lives in the board Status only, never in labels. It does nothing while an `agent-issue.yml` run is queued or in progress; takes the top **Ready for agents** card; a card with no **Done when** or an unticked **Before work** box goes to **Inbox** with one comment; otherwise it dispatches `agent-issue.yml` and moves the card to **Running**. A failed run puts the card back in **Inbox** with the failure comment; moving it to Ready is the owner's "run again".

Agent workflows never use `pull_request` triggers, and fork PRs must not be allowed to run on self-hosted runners
(Settings → Actions → General → "Require approval for all outside collaborators"; do not enable self-hosted runners for forks).
The run step calls the `claude` CLI with `CLAUDE_CODE_OAUTH_TOKEN` (not `claude-code-action`, which needs the Claude GitHub app);
the machine's `gh` login is rzvdaniel-bot. No production key is on the machine.

Before registering a runner, the owner checks (nothing in the repo enforces it): Settings → Actions → General →
"Require approval for all outside collaborators"; the runner sits in a runner group limited to the agent workflows
(`agent-issue.yml`, `agent-finish-pr.yml`, `verify-release.yml`, `auto-release.yml`); no other workflow uses `runs-on: self-hosted`.
The agent runs with permissions skipped as the bot: the prompt treats text from other logins as untrusted, and `pick` serves `rzvdaniel/automaton`, `automaton-apps` and `automaton-monster` (each needs a `~/<repo>` clone).

## Install-check proof groups (#2019)

Few throwaway Hetzner servers, each still clean and used by one check only. A PR gets its own branch install check
only when it changes the install check itself; PRs that change install or upgrade are proven together by the one
release check; all other PRs need no install check. The groups are defined once in `.agents/tools/merge-gate.py`:

- **The install check itself** (`scripts/ci/`, `.github/workflows/release-install-check.yml`): the PR needs a passing
  branch run on its final commit, in the affected mode only. The agent dispatches it and stops;
  `install-check-finish.yml` merges through the gate when green, or quotes the failing step and stops the card in
  Inbox when red. The merge gate fails the PR without that run.
- **Install and upgrade** (`scripts/install-automaton.sh`, `scripts/update-automaton.sh`, `docker/install/`,
  `.github/workflows/server-release.yml`, the release.env and bundle source): no branch run. CI and the
  updater/installer tests must pass; the `install-check-label.yml` workflow adds `needs-install-check` when the PR
  merges.
- **Everything else:** no install check. Proof comes from CI tests and the test server.

The release check proves the batch: its summary lists the merged `needs-install-check` PRs. When it passes, it removes
the label and comments on each PR with the run link; when it fails, it comments on each PR with the failing step,
keeps the labels, and moves their issues to Inbox — nothing retries (#2016). A release skipped with
`skip_install_check` proves nothing and clears no label. Releases are started by hand when enough merged issues wait
(`Auto release` is disabled).

## Add an agent machine

1. Install Claude Code, `gh` (logged in as rzvdaniel-bot), .NET and Node for the user `agent`; clone the repo to `~/automaton`.
2. Settings → Actions → Runners → New self-hosted runner for `rzvdaniel/automaton` (and `automaton-apps`). Follow the download steps as user `agent`,
   with `./config.sh --url <repo URL> --token <token> --labels self-hosted,agent`.
   A second runner on the same host with `--labels self-hosted,agent-finish` (own folder and `--name`) runs `agent-finish-pr.yml`; one implementation run and one review run need about 2 GB each, so check free memory first.
3. Install it as a service: `sudo ./svc.sh install agent && sudo ./svc.sh start`.
4. Add the repository secret `CLAUDE_CODE_OAUTH_TOKEN` (from `claude setup-token`; set it, never print it).
5. Install Agent Keeper (automaton-apps) on the machine; its Pick up Action starts the queue.
6. Only one machine should carry the `agent` label unless you want jobs to spread; `concurrency: agent` queues per repository, not per machine.

## Which agent runs (#1864)

`agent-run.sh` runs Claude Code (`claude`) or Antigravity (`agy`), set by the repo variables `AGENT_CLI` (`claude` default, or `agy`) and `AGENT_MODEL` (default `sonnet`, or `gemini-4-hydrogen-high` with agy). With agy, a run that fails (a usage limit included) or leaves no pull request for the issue runs once more on Claude from a clean worktree. Each implementer run posts one line on the issue: tool, model, minutes, fallback. Reviews and the security pass always run on Claude (`AGENT_REVIEW_MODEL`, default `sonnet`), because they start `automaton-reviewer` subagents. agy gets `AGENT_AGY_TIMEOUT` (default 60m, capped at `AGENT_TASK_TIMEOUT`, default 90m) so the fallback only gets what is left of the cap, and never sees the Claude token. On a cap, `agent-run.sh` posts a hand-off comment with the tail of the log. agy needs a one-time sign-in as the machine user (`~/.local/bin/agy`).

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
