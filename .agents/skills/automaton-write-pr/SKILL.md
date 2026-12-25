---
name: automaton-write-pr
description: Use whenever you open a pull request in Automaton or automaton-apps, from any flow, so every PR says what changed, how it was verified, how to revert it, what to check after release, and never closes its issue before production.
license: Apache-2.0
---

# Writing a pull request

## Title

What the change does for people, in the imperative: "Let app owners delete apps after losing Runner access (#533)".

## Body

Fill in [`.github/pull_request_template.md`](../../../.github/pull_request_template.md) and pass it with
`gh pr create --body-file`. The merge gate refuses a PR without "How verified", "Risk", "How to revert" and "Docs".
- **Docs** is one line: "updated `<page>`" (a page in `src/automaton-vue/docs` or an architecture guide) or
  "none, because ...". Ask "which user page does this change make wrong?" before you write "none". The verifier
  follows the page you name when it runs your "Check after release" list.

- A PR that changes UI (`*.vue`, the website, Studio or an app's web folder) shows at least one screenshot under **How verified**; the merge gate fails without an image.
- **How verified** is evidence, not a claim: one proof line per **Done when** item from the issue (run on the test
  server or a branch CI run), plus the commands and what came back. For a bug, name the test that failed before the
  fix. The merge gate warns when a Done when item has no proof line, and checks the proof by what the PR changes: a UI
  change (Studio, website, store, app UI) needs a screenshot (markdown image or `<img>`); an API, CLI, script,
  installer or deploy change needs a fenced code block with the command and its output (`curl -i` with the status code,
  or the CLI run); docs-only, tests-only, CI-only and dependency bumps need none. If proof is truly impossible, add a
  line `Proof: not possible, because ...`; the gate then warns and the reviewer judges it.
- **Check after release** is what the verifier will run on the test server, written so an agent that never saw your
  work can follow it: who signs in, what they do, what they see. It comes from the issue's "Done when". Every value in it (a setting, a limit, an input)
  must pass this PR's own validation, and every item must be runnable by an agent on the test server without breaking it (or name the install check's throwaway server or the test hook it runs on): check the minimum and maximum in the code before you write it.

Write `Closes #N` when the PR delivers the whole issue: GitHub closes it at merge. Write `Part of #N` when it
delivers only part: the issue then stays open and its card goes to Inbox after the merge. A lesson or script change that must say
`Part of #N` for the merge gate but finishes the issue adds the line `Delivers all of #N`; the card then ends in Done. The merge gate refuses a PR with neither.

## Documentation

Update documentation in the same PR when behaviour that administrators or users see changes, or
when architecture changes (`AGENTS.md`). User-facing behaviour (install, update, backup, Runners, CLI) is documented in `src/automaton-vue/docs`, nowhere else. Keep it brief: say what is true now, in a few sentences, in the existing
page. Do not add new pages, change logs or plans unless the task asks for them.

## Commits

Small commits are fine; the PR is squash-merged. End commit messages and the PR body with the attribution lines
your tool asks for.
