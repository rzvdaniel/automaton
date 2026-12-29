---
name: automaton-status
description: Use when the owner asks for a status ("Status?", "End of day") or a morning report ("Morning", "What happened overnight?"). Answers in chat from real GitHub, queue and gate data; no page.
---

# Status in chat

Answer in the chat. No artifact or page.

| Owner says | Report |
|---|---|
| "Status?", "End of day", any time | **Day** |
| "Morning", "What happened overnight?" | **Morning** (adds Overnight and Inbox) |

## Gather (real data only)

Never fill a row from memory of the session. Each row comes from one of these, and links to it:

| Section | Source |
|---|---|
| Merged | `gh pr list -R <repo> --state merged --search "merged:>=<day>"` for each repo in the config |
| Closed as live | `gh issue list --state closed --search "closed:>=<day>"` |
| Filed | `gh issue list --state all --search "created:>=<day>"`, grouped by parent issue |
| Waiting | open PRs (skip dependency bumps) and `python .agents/tools/merge-gate.py <pr>`: say what each needs |
| Agents now | agent board items with Status `Ready for agents`, `Running` or `Verify` (`gh project item-list 17 --owner rzvdaniel`); nothing picks up `Ready for agents` by itself: a person or a session starts `agent-issue.yml`. `Verify` means the PR is open or already merged and waiting for release: `Release X.Y.Z` cards are release cards, not agent work: report one in `Releasing` or `Verify` as the release state, not as an agent. For the others, read each card's linked PR state (`gh pr list --state all --search "<issue> in:body"`), never only open PRs, and report it as "merged, not released" or "open: <what blocks it>" |
| Overnight (Morning) | `Agent issue` runs since 20:00 the day before (`gh run list -R rzvdaniel/automaton --workflow "Agent issue" --created ">=<yesterday>T20:00:00Z"`) with their result, board items moved to `Verify`/`Done`, and the newest morning report |
| Lessons (End of day; Morning on Mondays) | open issues labelled `lesson` in each repo of the config, one line each with a recommendation (fix now / later / drop); Mondays add the week's count: filed, closed, reopened as `recurred` |
| Failures and lessons (Day and Morning) | every blocking failure since the last report, read from GitHub, never memory: failed release checks (`gh run list -R rzvdaniel/automaton --workflow "Verify release" --status failure --created ">=<since>"`), failed install checks on main (`gh run list -R rzvdaniel/automaton --workflow "Release install check" --branch main --status failure --created ">=<since>"`), and cards moved to Inbox (comments "Moved to Inbox" on issues since then). One line each: the run or card link and its lesson issue (`gh issue list --label lesson --search "<run id or title>"`), or "no lesson yet" |
| Inbox (Morning) | board items with Status `Inbox` on the agent board in the config, newest first |
| Stale Verify | issues in Verify whose PR merged before the previous release (`release-report.py`, tags `server-v*`) and that lack `verified`, `verified-env-gap`, `verified-partial` or `verification-failed`: list them under **Needs you** as a warning ("verification did not run"; check the `Verify release` workflow) |
| Health | test server and production answer (`/api/install/status`), versions from `automaton installation-status` |
| Needs you | owner actions, gate results that wait on the owner, and anything blocked on a decision |

## Write

- **Needs you** first, then **Failures and lessons**, then Agents now, Waiting, Merged, Closed, Filed (Morning: Overnight and Inbox after Needs you).
- Time (UTC) and each environment's version in the first line.
- Short bullets, one item each, with the issue or PR number and its short title ("#1795 (install with your own certificate)"). Empty sections get one line ("Nothing ran overnight").
- Group long lists (Filed) by parent issue, several numbers per bullet, each with a few words of title.
