---
name: automaton-implement-issue
description: Use when implementing a feature or fixing a bug in Automaton from the issue to a merged pull request - claim, branch, tests, evidence, PR, review, merge - and then handing over to (or running) the release check, with as few owner interruptions as possible.
license: Apache-2.0
---

# Automaton implement issue

One agent takes one issue from request to a merged pull request, then delivers it or hands it to the verifier. Read
the area skills that `AGENTS.md` lists for the code you touch; this skill is only the loop around them.

## Ground rules

- **Decide, do not wait.** Ask the owner only for product decisions. High-tier changes merge through the gate like any other
  ([PR review](../pr-review/SKILL.md)); the production deploy needs the owner. If running something would answer the question (behaviour, output, timing,
  layout), run it and decide from the result.
- **When you do need the owner, do not stop.** Post the question on the issue with the options and the one you would
  pick, move the card to Inbox (`agent-board.sh move <repo> <N> Inbox`), and continue with everything that does not depend on the answer. If nothing
  is left, take the next issue.
- **Spend tokens on the change, not on searching.** Start from the files and facts the task names; read files in
  parts; don't print large logs, whole transcripts or lock files into the conversation.
- **Never end your turn on a wait.** Wait for CI and releases in the foreground (`gh pr checks <N> --watch`,
  `gh run watch`). A turn that ends while a background job runs leaves the task idle until someone notices.
  Run tests and builds in the foreground, and never wait with `pgrep -f`: it finds its own shell and does not end.
  Do the work itself in the foreground too: if you hand a part to a subagent, wait for its result before you end. A run
  that ends while a background subagent works finishes with nothing done, and the run ends with nothing done (#1625).
  Never dispatch an install check on a branch (#2034): the gate has no install-check rule; the release check is the only one.
- **Others work beside you.** Use your own worktree and branch. Touch only the files your issue needs. Do not upgrade
  the test server or cut a release while an orchestrator is running a batch.
- **Never test over an installed catalog app.** To try a branch build of a catalog app, install it as a separate `e2e-` app and deploy there; deploying over the installed app marks it edited and its next update warns the owner (#1956).
- **Destructive scripts run only in a throwaway place.** Test anything that deletes, uninstalls, restores or prunes in a
  throwaway container or on runner-02, never on a host with a live server (check `docker` is not the real one).
- **Stop only what you started.** Kill the PIDs you launched (mock servers, dev servers), never by image name
  (`taskkill /IM python.exe`, `pkill python`): that kills every such process on the host, including the owner's.
- **Report what you break first.** If a command changed or broke anything outside the task, say so first in the handoff;
  a fix does not replace the report.
- The sign-up, server, secrets and production rules in `AGENTS.md` apply at every step.

## Steps

Create a to-do item for each step and tick them off.

1. **Claim.** Find the issue, or create it first ([write-issue skill](../automaton-write-issue/SKILL.md)). With no
   task given, take the highest-priority open issue labelled `agent:ready` that is not `agent:in-progress`. If it has
   a card in Inbox or an issue-check comment naming missing sections, stop before claiming: do not build or add `agent:in-progress`; comment what is missing (the
   issue-check comment names it), report it in the handoff, and build only once the issue is fixed. Otherwise add
   `agent:in-progress`, set the board Status to In Progress, and comment your branch name; skip an issue another
   agent already claimed. Read its parent and blockers and restate its "Done when".
2. **Build.** Branch from `main`. For a bug, reproduce it first on the surface where it shows (API, CLI or Studio)
   and commit a failing test before the fix. Add tests for new behaviour, including who gets 200, 403 and 404.
3. **Show it works.** Run each **Done when** check from the issue on the test server or in CI before asking
   for review, and paste one proof line per Done when item under **How verified** in the PR (the merge gate warns when
   a Done when item has no proof line). Run the tests for what you changed and, for Studio,
   `npx vue-tsc --noEmit -p tsconfig.app.json` in `src/automaton-studio-vue`. `main` is green, so every failure is
   yours; never skip or delete a failing test unless the test itself is wrong, and say so in the PR. Keep the evidence
   for the PR: the commands and what came back, for a bug the test that failed before and passes now, for a UI change a
   screenshot of this branch running locally. "Done" without output is a claim, not evidence.
   **Before you push**, run the checks CI runs that a plain build skips (#1736), picked from the changed paths:
   - Description: `bash scripts/ci/pre-pr-check.sh --body <PR description file>` checks it the way the merge gate does (issue, headings, proof) and looks for a missing `Comments:` line, in seconds. It starts no tests (#2689).
   - Tests: only those for what you changed. CI runs the full sets in minutes and nothing merges before they pass, so do not run whole test projects or the whole solution build. If the host cannot run a test, leave it to CI and say so in the PR.
   - C# (`src/**/*.cs`): `dotnet test src/UnitTests/Automaton.<Project>.Tests --filter <TestClass>`. CI also fails on analyzer errors, such as a method above complexity 15 (CA1502).
   - Scripts: `bash -n <script>` and its own test in `scripts/tests/`.
   - Website (`src/automaton-vue/`): `npm run build` there (runs `vue-tsc -b`, the strict type check the image build uses).
     Studio: `npx vue-tsc --noEmit -p tsconfig.app.json` and `npm run lint:check -- --quiet`.
   - Guidance seeds (`src/Automaton.AiGuidance/`, its embedded seed files): run
     `dotnet test src/UnitTests/Automaton.Api.Tests --filter AiGuidanceSeedExportTests`. If
     `GuidanceOutput_IsByteForByteTheOutputOfTheDatabaseBackedRuntime` fails after an intended change, copy the new SHA-256
     values from its failure output into the `expected` list in `AiGuidanceSeedExportTests.cs`.
   - Docs (`src/automaton-vue/docs`, `docs/`): `node scripts/check-doc-links.mjs`.
   - Studio UI proof (#2168): on the test server run `scripts/agent-studio-check.sh [check]` (checks live in
     `src/automaton-studio-vue/smoke/checks/*.check.ts`). It serves your checkout's Studio on loopback, proxies `/api` to the
     test server named in `.agents/environment.md`, signs in from `accounts.env` and saves screenshots; attach the command,
     output and screenshot to the PR. Viewing checks change nothing; saving checks use throwaway `e2e-` apps. A change that
     also needs new API code cannot be proven this way: say so in the PR instead of "not run".
   - Install check (`scripts/ci/release-install-check.sh`): iterate against the test server with `--only <steps> --target <test server>` (e.g. `scripts/ci/release-install-check.sh --only smoke --target <test server>`, never `restore`) to get feedback in minutes.
     A check also runs on the previous release before the upgrade, so it must pass there or be skipped for it. Proof that
     something was removed belongs in the PR (or a unit test), never in the install check.
4. **Docs.** Find every user page the change makes wrong: search `src/automaton-vue/docs` for the feature's words
   (commands, labels, messages). Update them in this PR and name them on the Docs line; "none" only with a real reason.
   An app's own `docs/` (apps repository) are part of that app's change too. There is no separate docs walk before a release.
5. **PR.** Open it as the [write-PR skill](../automaton-write-pr/SKILL.md) describes, including the "Check after
   release" list. Every item must be runnable by an agent on the test server without breaking it; if not, name where it
   runs instead (the install check's throwaway server) or the test hook that triggers it. Owner-only checks are a review
   finding unless the PR says why and the owner agreed. Start step 6 while CI runs. An empty check list means the run has not started; it is not a pass.
6. **Review.** Follow the [PR review skill](../pr-review/SKILL.md): tier, independent review, security pass where it
   applies, at most two rounds. For a high tier, spawn a separate `automaton-reviewer` subagent for the security pass.
   Start every review and security pass as the `automaton-reviewer` agent
   ([definition](../../../.claude/agents/automaton-reviewer.md)), never a generic agent. In an agent run the finish
   script starts them and records the results; outside one, they are recorded with `merge-gate.py --record`
   (pr-review, Who records a review). If this machine has no `rzvdaniel-warden` login, say so in the handoff; never
   record your own review of your change.
7. **Merge.** Run `python3 .agents/tools/merge-gate.py <N> --merge`; it squash-merges and deletes the branch only on
   PASS. Never run `gh pr merge` yourself. Then watch the `main` run for your commit. Also hold anything the owner said to hold.
8. **Deliver.** Follow the [verify-release skill](../automaton-verify-release/SKILL.md).
   - *Working alone:* release, upgrade the test server, run your "Check after release" list as real users, attach
     the proof and label the issue.
   - *In a batch* (the orchestrator said so): stop after the merge. The verifier runs your list on the batch release.
     Your handoff says the PR is merged and waiting for the batch check.
9. **Hand off.** Remove `agent:in-progress` when the issue is handed to the verifier. Open
   issues for gaps you found. If the issue completes a roadmap step or testing showed the docs are wrong, fix
   `docs/roadmap/README.md` or the docs (user pages in `src/automaton-vue/docs`) in a small follow-up PR.

## Handoff

A short list: what changed, the PR, the merge-gate output, tests run and their counts, the release and proof (or
"waiting for the batch check"), and anything waiting for the owner, with links. Mark what you did not check as "not
checked", with the reason. Do not leave an issue open for a check you can run yourself.
