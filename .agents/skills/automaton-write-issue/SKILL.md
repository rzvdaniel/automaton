---
name: automaton-write-issue
description: Use whenever you create a GitHub issue in Automaton - a bug, feature, gap found while testing, or follow-up - from any flow, so every issue has the same short shape, a clear "Done when" and its place on the project board.
license: Apache-2.0
---

# Writing an issue

Create an issue before building when the request came from chat, and for every gap found while testing.

## One issue or several

Combine small fixes into one issue so one agent run, review and gate cover them: up to 3-4 fixes in the same area
(Studio UI, even on different pages; one app; docs and text), each with its own line under **Done when**. Write them
as one issue from the start. Keep separate: security, auth, installer or backup changes; anything large or uncertain;
changes in different repositories or layers (Studio and Runner). If review blocks one part of a combined PR, split
that part out instead of holding the rest.

## Title

What should be true, in plain words: "An app owner can delete their app after losing Runner access", not
"Fix delete bug".

## Body

The section names are those of the issue forms in `.github/ISSUE_TEMPLATE/` (`feature.yml`, `bug.yml`), the one source;
`.agents/tools/issue-check.py` comments on an issue when a required section is missing, a **Done when** item
names no check, a **Done when** item needs a human or a browser session without naming the check that runs it
(e.g. Playwright), the body names Codex, Gemini or Antigravity as an agent tool to use or keep, or a **Before work**
box is unticked. `Before work` and `Related` are optional. **Design** is required only when the issue names a `.vue` file or a screen folder (Studio, website, an app's web folder): `Mock: <link to a comment on this issue>` or `No mock: <reason>`. A mock is needed for a new layout, a redesign or a style change; text and behaviour fixes use `No mock`. The linked comment is by the owner or the bot and holds the mock (collapsed HTML or images); mocks are never committed. The check skips issues already `agent:in-progress`.

For a bug:

```markdown
**Problem**
What goes wrong and who it affects, in one or two sentences.

**Steps**
1. …
2. …

**Result**
What happens, with the exact error or status code.

**Expected**
What should happen instead.

**Before work**
Optional: owner-only prerequisites (tokens, accounts, console clicks), one checkbox each (`- [ ] ...`).

**Done when**
Each item says how an agent checks it and where (test server, install check, CI run).

**Design**
Only for screen work: `Mock: <comment link>` or `No mock: <reason>`.

**Related**
Optional: issues, PRs and files by path.
```

For a feature:

```markdown
**Goal**
As a <role>, I want <capability>, so that <benefit>.

**Example**
A concrete case: who does what, and what they see.

**Suggestion**
- The simplest approach you see, one idea per bullet.
- A table when there are options (see Formatting):

  | Mode | What happens |
  |---|---|
  | Off | nothing |
  | **Notify** (default) | "0.2.174 available", with the release notes |

- Out of scope: what this issue will not do.

**Before work**
Optional: owner-only prerequisites (tokens, accounts, console clicks), one checkbox each (`- [ ] ...`).

**Done when**
Each item says how an agent checks it and where (test server, install check, CI run).

**Related**
Optional: issues, PRs and files by path.
```

**Done when** names an end-to-end check, not "tests pass": each item must say how an agent checks it and where (test
server, install check, CI run). If only a unit test can cover it (for example it needs a fresh server), say so; the
issue then gets `verified-partial` until someone runs the real check. A Done when item never uses a timing target
(minutes, timeouts) as pass/fail for a CI check; report the duration instead (#2090: a 15-minute target failed a
check that took 18m51s without finding a product fault).

**Before work** holds owner-only prerequisites (tokens, accounts, console clicks) with one checkbox (`- [ ]`) each.
`.agents/tools/issue-check.py` comments while any **Before work** box is unticked (or when a **Done when**
item names no check), so nobody starts an agent on the issue until the owner has ticked the box and fixed the
item.

**Gate** (issues labelled `lesson` only) names the file the fix adds or changes under `.agents/tools/`,
`.github/workflows/`, `scripts/` or a test file: a lesson ends in a measure written in code, not a note in a skill.
Without it `.agents/tools/issue-check.py` labels the issue `needs-shape` and agents skip it, and `merge-gate.py` fails a
PR that closes a lesson but changes none of those files (use `Part of #N` for a docs-only step).

Keep it short. Link related issues and PRs by number. No credentials, hostnames from secrets, or customer data.

## UI changes

No mock is required. Describe each state of the screen in words and name the existing page or component to reuse.
If the owner asks for a mock first, put the decisions in the issue text; do not commit mock files.

## Formatting

So issues read well for people and agents alike:

- A **table** for options, modes, settings, permissions or a before/after: one row per item, a short "What happens" column.
- A **Mermaid** diagram (`flowchart` or `sequenceDiagram` in a `mermaid` code block) only when a flow has 3+ steps or 3+
  parts talking to each other, under about 10 nodes. GitHub renders it; agents read the text.
- Numbered lists for steps, bullets for everything else; one idea per bullet.
- Code blocks for commands, errors, config and file paths. Quote error text exactly.
- Bold only the key term at the start of a bullet, or the default choice.
- No ASCII-art boxes, images of text or emoji. Plain words; name things the way the UI names them.

## Check it

1. **Before creating**, save the body to a file and run the checker on it from the repository root. Fix what it lists;
   `[]` means nothing is missing. Put the issue's labels in `labels`:

   ```bash
   python3 - issue.md <<'EOF'
   import runpy, sys
   labels = {"enhancement"}
   check = runpy.run_path(".agents/tools/issue-check.py")
   print(check["missing"](open(sys.argv[1], encoding="utf-8").read(), labels))
   EOF
   ```

   A `Mock:` link is always listed here, because the checker can only confirm it on GitHub.
2. **After creating or editing**, wait for the `Issue check` workflow run of this issue to finish. A run that failed is not
   a pass. Then read the issue: a comment starting "This feature issue needs attention" (or "This bug issue") or the label
   `needs-shape` means it is not ready. Edit the issue; the check runs again and removes both when it is fixed.
3. Report the issue as done only when the check passed. If you could not check it, say so.

## Board

If you maintain the project boards, put the issue on the right board with its fields and parent issue, as
`.agents/environment.md` describes (boards, fields, parents per kind of work). Contributors without board access skip this: the
maintainers place the issue. Add a sub-issue with
`gh api -X POST repos/<owner>/<repo>/issues/<parent>/sub_issues -F sub_issue_id=<issue id>`.
