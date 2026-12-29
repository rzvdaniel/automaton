import importlib.util, unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("ic", Path(__file__).with_name("issue-check.py"))
ic = importlib.util.module_from_spec(spec); spec.loader.exec_module(ic)

FEATURE = "**Goal**\nx\n\n**Example**\ny\n\n**Suggestion**\n- z\n\n**Done when**\n- checked on the test server\n\n**Related**\n#1\n"
BUG = "### Problem\na\n\n### Steps\n1. b\n\n### Result\nc\n\n### Expected\nd\n\n### Done when\n- verified in CI run\n"


SCREEN = FEATURE.replace("**Related**", "**Related**\nsrc/automaton-studio-vue/src/BackupsPanel.vue\n")
LINK = "https://github.com/rzvdaniel/automaton/issues/7#issuecomment-99"


class Design(unittest.TestCase):
    def check(self, design, author="rzvdaniel-bot", labels=frozenset(), body=SCREEN):
        body = body + ("\n**Design**\n" + design + "\n" if design is not None else "")
        return ic.missing(body, set(labels), 7, "rzvdaniel/automaton", lambda r, c: author)

    def test_screen_file_needs_design(self):
        self.assertEqual(len(self.check(None)), 1)
        self.assertEqual(len(self.check("")), 1)

    def test_no_mock_needs_reason(self):
        self.assertEqual(self.check("No mock: fixes a wrong label"), [])
        self.assertEqual(len(self.check("No mock:")), 1)

    def test_mock_link_must_be_trusted_and_on_this_issue(self):
        self.assertEqual(self.check("Mock: " + LINK), [])
        self.assertEqual(self.check("Mock: " + LINK, author="rzvdaniel"), [])
        self.assertEqual(len(self.check("Mock: " + LINK, author="stranger")), 1)
        self.assertEqual(len(self.check("Mock: " + LINK, author=None)), 1)
        self.assertEqual(len(self.check("Mock: " + LINK.replace("/7#", "/8#"))), 1)
        self.assertEqual(len(self.check("Mock: soon")), 1)

    def test_no_screen_file_or_running_issue_unaffected(self):
        self.assertEqual(self.check(None, body=FEATURE), [])
        self.assertEqual(self.check(None, labels={"agent:in-progress"}), [])
        self.assertEqual(self.check(None, body=FEATURE + "see a `.vue` file and src/automaton-vue/docs/x.md"), [])


class Missing(unittest.TestCase):
    def test_complete_feature_and_bug(self):
        self.assertEqual(ic.missing(FEATURE, set()), [])
        self.assertEqual(ic.missing(BUG, set()), [])
        self.assertEqual(ic.missing(FEATURE.replace("\n", "\r\n"), set()), [])

    def test_colon_inside_bold(self):
        self.assertEqual(ic.missing(FEATURE.replace("**Goal**", "**Goal:**"), set()), [])

    def test_related_is_optional(self):
        self.assertEqual(ic.missing(FEATURE.split("**Related**")[0], set()), [])

    def test_kind_from_label_or_problem_heading(self):
        self.assertEqual(ic.missing(FEATURE, {"bug"}), ["Problem", "Steps", "Result", "Expected"])
        self.assertEqual(ic.kind(set(), ic.sections(BUG)), "bug")
        self.assertEqual(ic.kind(set(), ic.sections(FEATURE)), "feature")

    def test_missing_sections_listed(self):
        self.assertEqual(ic.missing("**Goal**\nx\n**Done when**\n- checked on test server", set()), ["Example", "Suggestion"])
        self.assertEqual(ic.missing("", set()), ["Goal", "Example", "Suggestion", "Done when"])
        self.assertEqual(ic.missing(None, set()), ["Goal", "Example", "Suggestion", "Done when"])

    def test_empty_done_when(self):
        for empty in ("", "  \n", "_No response_"):
            body = FEATURE.replace("- checked on the test server", empty)
            self.assertEqual(ic.missing(body, set()), ["Done when (empty)"], repr(empty))

    def test_done_when_requires_check_per_item(self):
        body = FEATURE.replace("- checked on the test server", "- feature works")
        self.assertEqual(
            ic.missing(body, set()),
            ["Done when (each item must say how and where an agent checks it, e.g. test server, install check, CI run)"],
        )
        mixed = FEATURE.replace(
            "- checked on the test server",
            "- verified on the test server\n- button looks nice",
        )
        self.assertEqual(
            ic.missing(mixed, set()),
            ["Done when (each item must say how and where an agent checks it, e.g. test server, install check, CI run)",
             "Done when (an item needing a human or a browser session must name the check that runs it, e.g. Playwright)"],
        )
        good_multi = FEATURE.replace(
            "- checked on the test server",
            "- verified on the test server\n- install check passes on throwaway host\n- CI run is green",
        )
        self.assertEqual(ic.missing(good_multi, set()), [])

    def test_ui_issue_needs_no_design(self):
        for area in ("area:studio", "area:website", "area:apps"):
            self.assertEqual(ic.missing(FEATURE, {area}), [])

    def test_before_work_unticked_flags_and_ticked_clears(self):
        unticked = FEATURE + "\n**Before work**\n- [ ] Set AGENT_GH_TOKEN\n- [x] Create account\n"
        self.assertEqual(ic.missing(unticked, set()), ["Before work (unticked prerequisite)"])
        ticked = FEATURE + "\n**Before work**\n- [x] Set AGENT_GH_TOKEN\n- [X] Create account\n"
        self.assertEqual(ic.missing(ticked, set()), [])

    def test_before_work_heading_ends_done_when(self):
        body = "**Goal**\na\n**Example**\nb\n**Suggestion**\nc\n**Done when**\n**Before work**\n- [x] ready on test server"
        self.assertEqual(ic.missing(body, set()), ["Done when (empty)"])

    def test_done_when_ends_at_next_heading(self):
        body = "**Goal**\na\n**Example**\nb\n**Suggestion**\nc\n**Done when**\n**Related**\n#1"
        self.assertEqual(ic.missing(body, set()), ["Done when (empty)"])

    def test_words_in_prose_are_not_headings(self):
        body = FEATURE.replace("- z", "- the Goal is to Done when")
        self.assertEqual(ic.missing(body, set()), [])


class RuleBreakers(unittest.TestCase):
    TOOLS = "Tools (names Codex, Gemini or Antigravity as an agent tool to use or keep)"
    HUMAN = "Done when (an item needing a human or a browser session must name the check that runs it, e.g. Playwright)"

    def test_banned_tool_name_flags_tools(self):
        for name in ("Codex", "codex", "Gemini CLI", "Antigravity"):
            body = FEATURE.replace("- z", f"- keep the grid (Claude Code, {name}) as an option")
            self.assertIn(self.TOOLS, ic.missing(body, set()), name)

    def test_rule_talk_about_banned_names_is_ok(self):
        body = FEATURE.replace("- z", "- names Codex, Gemini or Antigravity as an agent tool to use or keep")
        self.assertEqual(ic.missing(body, set()), [])
        body = FEATURE.replace("**Example**\ny", "**Example**\nIt named Codex and Gemini CLI as tools to keep")
        self.assertEqual(ic.missing(body, set()), [])
        body = FEATURE.replace("- z", "- use Claude Code on the test server")
        self.assertEqual(ic.missing(body, set()), [])

    def test_human_or_browser_done_when_needs_named_check(self):
        bad = FEATURE.replace(
            "- checked on the test server",
            "- pages verified in a browser in light and dark mode (locally or on the test server)",
        )
        self.assertIn(self.HUMAN, ic.missing(bad, set()))
        for item in ("- check manually on the test server",
                     "- button looks nice on the test server",
                     "- wording reviewed by the owner on the test server",
                     "- owner checks the wording on the test server",
                     "- verified by hand on the test server"):
            body = FEATURE.replace("- checked on the test server", item)
            self.assertIn(self.HUMAN, ic.missing(body, set()), item)

    def test_named_check_clears_human_or_browser_item(self):
        for item in ("- pages render in light and dark mode, screenshots compared (Playwright on the test server)",
                     "- verified in a browser via Playwright on the test server",
                     "- pages render in light and dark mode (CI run)",
                     "- reproduced in Visual Studio on the test server",
                     "- an app owner can delete their app (verified on the test server)",
                     "- updated the user manual on the test server"):
            body = FEATURE.replace("- checked on the test server", item)
            self.assertEqual(ic.missing(body, set()), [], item)


class Run(unittest.TestCase):
    def setUp(self):
        self.calls, self.comments = [], []
        ic.api = self.api

    def api(self, method, path, data=None):
        self.calls.append((method, path.split("?")[0], data))
        if method == "GET":
            return self.comments

    def event(self, body, labels=()):
        return {"issue": {"number": 7, "body": body, "labels": [{"name": n} for n in labels]}}

    def test_flags_once_with_comment_only(self):
        self.assertTrue(ic.run(self.event("**Goal**\nx"), "o/r").startswith("flagged"))
        methods = [(m, p) for m, p, _ in self.calls]
        self.assertIn(("POST", "repos/o/r/issues/7/comments"), methods)
        self.assertNotIn(("POST", "repos/o/r/issues/7/labels"), methods)

    def test_question_and_foreign_comment(self):
        self.assertEqual(ic.run(self.event("x", ["question"]), "o/r"), "skipped")
        self.comments = [{"id": 6, "body": ic.MARKER, "user": {"login": "someone"}}]
        self.assertIsNone(ic.find_comment("o/r", 7))

    def test_edits_same_comment(self):
        self.comments = [{"id": 5, "body": ic.MARKER + "\nold", "user": {"login": "github-actions[bot]"}}]
        ic.run(self.event("**Goal**\nx", []), "o/r")
        self.assertEqual([(m, p) for m, p, _ in self.calls if m != "GET"], [("PATCH", "repos/o/r/issues/comments/5")])

    def test_fixed_removes_comment(self):
        self.comments = [{"id": 5, "body": ic.MARKER + "\nold", "user": {"login": "github-actions[bot]"}}]
        self.assertEqual(ic.run(self.event(FEATURE, ["area:ci"]), "o/r"), "ok")
        self.assertEqual([(m, p) for m, p, _ in self.calls if m != "GET"],
                         [("DELETE", "repos/o/r/issues/comments/5")])

    def test_valid_issue_with_area_does_nothing(self):
        ic.run(self.event(FEATURE, ["area:ci"]), "o/r")
        self.assertEqual([c for c in self.calls if c[0] != "GET"], [])

    def test_valid_issue_without_area_gets_only_a_hint(self):
        self.assertTrue(ic.run(self.event(FEATURE), "o/r").startswith("ok"))
        self.assertEqual([c for c in self.calls if c[0] != "GET"],
                         [("POST", "repos/o/r/issues/7/comments", {"body": ic.MARKER + "\n\n" + ic.AREA_HINT})])

    def test_flagged_issue_gets_the_hint_only_without_area(self):
        for labels, hinted in (([], True), (["area:ci"], False)):
            self.calls = []
            self.assertTrue(ic.run(self.event("**Goal**\nx", labels), "o/r").startswith("flagged"))
            self.assertEqual(ic.AREA_HINT in self.calls[-1][2]["body"], hinted)

    def test_skip_labels_and_pull_requests(self):
        for l in ic.SKIP_LABELS:
            self.assertEqual(ic.run(self.event("", [l]), "o/r"), "skipped")
        e = self.event(""); e["issue"]["pull_request"] = {}
        self.assertEqual(ic.run(e, "o/r"), "skipped")
        r = self.event(""); r["issue"]["title"] = "Release 0.2.200"
        self.assertEqual(ic.run(r, "o/r"), "skipped")
        self.assertEqual(self.calls, [])

    def test_comment_never_repeats_body(self):
        text = ic.comment_text("feature", ic.missing("**Goal**\n$(rm -rf /) @everyone", set()))
        self.assertNotIn("rm -rf", text); self.assertNotIn("@everyone", text)

    def label_posts(self):
        return [(m, p, d) for m, p, d in self.calls if m == "POST" and p == "repos/o/r/issues/7/labels"]

    def test_banned_tool_adds_needs_shape(self):
        body = FEATURE.replace("- z", "- keep Codex in the tools grid")
        self.assertTrue(ic.run(self.event(body), "o/r").startswith("flagged"))
        self.assertEqual(self.label_posts(), [("POST", "repos/o/r/issues/7/labels", {"labels": ["needs-shape"]})])

    def test_human_browser_done_when_adds_needs_shape(self):
        body = FEATURE.replace("- checked on the test server",
                               "- verified in a browser in light and dark mode on the test server")
        self.assertTrue(ic.run(self.event(body), "o/r").startswith("flagged"))
        self.assertEqual(self.label_posts(), [("POST", "repos/o/r/issues/7/labels", {"labels": ["needs-shape"]})])

    def test_fixed_removes_needs_shape_on_plain_issue(self):
        self.assertEqual(ic.run(self.event(FEATURE, ["needs-shape", "area:ci"]), "o/r"), "ok")
        self.assertIn(("DELETE", "repos/o/r/issues/7/labels/needs-shape", None), self.calls)


class LessonGate(unittest.TestCase):
    def test_lesson_needs_gate_naming_code(self):
        self.assertTrue(any(n.startswith("Gate") for n in ic.missing(FEATURE, {"lesson"})))
        docs = FEATURE + "\n**Gate**\nAdd a note to docs/x.md\n"
        self.assertTrue(any(n.startswith("Gate") for n in ic.missing(docs, {"lesson"})))

    def test_lesson_with_gate_path_is_ok(self):
        for path in (".agents/tools/merge-gate.py", ".github/workflows/x.yml", "scripts/ci/a.sh", "test_merge_gate.py"):
            body = FEATURE + f"\n**Gate**\n`{path}` fails it\n"
            self.assertEqual(ic.missing(body, {"lesson"}), [], path)

    def test_non_lesson_needs_no_gate(self):
        self.assertEqual(ic.missing(FEATURE, set()), [])


if __name__ == "__main__": unittest.main()
