Part of #<issue> only when this PR delivers part of it. (PRs from the issue's linked branch close it at merge.)

- **<behaviour>:** what changed and why, one line each.
- **Docs:** `updated <page>` (user pages are in `src/automaton-vue/docs`; also Admin or architecture docs) or `none, because ...`.
- **Tests:** what was added.

**How verified:** one proof line per Done when item from the issue (run on the test server or a branch CI run), plus what you ran and what came back (test projects and pass counts, the command and its output, a screenshot for a UI change, a fenced block with the command and its output for API/CLI/scripts; or `Proof: not possible, because ...`). Say plainly what was not run.
**Risk:** low, medium or high (see the PR review skill), and what could break.
**How to revert:** "revert this PR", or what else is needed (a migration, a setting, a Runner upgrade).
**Check after release:** the steps to run on the test server once this is released, one line each with the expected result. "Nothing" for changes that do not reach a server.

**Not in this PR:** anything from the issue left for later, with the follow-up issue number.
