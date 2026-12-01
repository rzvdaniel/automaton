import importlib.util
import json
import os
import unittest
from pathlib import Path
from unittest import mock

TOOLS_DIR = Path(__file__).parent
spec = importlib.util.spec_from_file_location("rcb", TOOLS_DIR / "release-check-batch.py")
rcb = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rcb)

PRS = [
    {"number": 2007, "title": "Point Catalog at Shelf Keeper", "url": "https://example/runs/o/r/pull/2007",
     "body": "Closes #1931."},
    {"number": 2017, "title": "Let an upgrade drop the retired store image",
     "url": "https://example/runs/o/r/pull/2017", "body": "Part of #1931."},
]


class BatchTests(unittest.TestCase):
    def _make_runner(self, prs=PRS, fail=()):
        calls = []

        def run_cmd(cmd, env=None):
            calls.append((cmd, env or {}))
            if cmd[:3] == ["gh", "pr", "list"]:
                return 0, json.dumps(prs)
            if any("agent-board.sh" in a for a in cmd):
                return (1, "no card") if "board" in fail else (0, "")
            if cmd[:3] in (["gh", "pr", "comment"], ["gh", "issue", "comment"]):
                return (1, "nope") if "comment" in fail else (0, "")
            if cmd[:3] == ["gh", "pr", "edit"]:
                return (1, "nope") if "edit" in fail else (0, "")
            return 0, ""

        return run_cmd, calls

    def test_list_summarizes_each_pr(self):
        text = rcb.summary(PRS)
        self.assertIn("#2007", text)
        self.assertIn("Point Catalog at Shelf Keeper", text)
        self.assertIn("#2017", text)

    def test_list_with_no_pr_says_none(self):
        self.assertIn("None", rcb.summary([]))
        self.assertIn("needs-install-check", rcb.summary([]))

    def test_passed_removes_the_label_and_comments_with_the_run_link(self):
        run_cmd, calls = self._make_runner()
        self.assertEqual(rcb.finish_passed("o/r", "https://example/runs/9", run_cmd=run_cmd), 0)
        edits = [c for c, _ in calls if c[:3] == ["gh", "pr", "edit"]]
        self.assertEqual(len(edits), 2)
        self.assertTrue(all("--remove-label" in c and "needs-install-check" in c for c in edits))
        comments = [c for c, _ in calls if c[:3] == ["gh", "pr", "comment"]]
        self.assertEqual(len(comments), 2)
        self.assertTrue(all("https://example/runs/9" in c[-1] for c in comments))
        self.assertEqual([c for c, _ in calls if any("agent-board.sh" in a for a in c)], [])

    def test_passed_with_no_pr_is_quiet_success(self):
        run_cmd, _ = self._make_runner(prs=[])
        self.assertEqual(rcb.finish_passed("o/r", "https://example/runs/9", run_cmd=run_cmd), 0)

    def test_passed_reports_each_failure_and_returns_one(self):
        run_cmd, _ = self._make_runner(fail=("edit",))
        self.assertEqual(rcb.finish_passed("o/r", "https://example/runs/9", run_cmd=run_cmd), 1)

    def test_failed_comments_keeps_labels_and_moves_issues_to_inbox(self):
        run_cmd, calls = self._make_runner()
        with mock.patch.dict(os.environ, {"AGENT_GH_TOKEN": "t"}):
            self.assertEqual(rcb.finish_failed("o/r", "https://example/runs/9", "", "Fresh install smoke",
                                               run_cmd=run_cmd, tools_dir=TOOLS_DIR), 0)
        self.assertEqual([c for c, _ in calls if c[:3] == ["gh", "pr", "edit"]], [])
        pr_comments = [c for c, _ in calls if c[:3] == ["gh", "pr", "comment"]]
        self.assertEqual(len(pr_comments), 2)
        self.assertTrue(all("Fresh install smoke" in c[-1] for c in pr_comments))
        self.assertTrue(all("https://example/runs/9" in c[-1] for c in pr_comments))
        self.assertTrue(all("needs-install-check` stays" in c[-1] for c in pr_comments))
        issue_comments = [c for c, _ in calls if c[:3] == ["gh", "issue", "comment"]]
        self.assertEqual([c[3] for c in issue_comments], ["1931", "1931"])
        moves = [(c, e) for c, e in calls if any("agent-board.sh" in a for a in c)]
        self.assertEqual(len(moves), 2)
        self.assertTrue(all(c[-3:] == ["o/r", "1931", "Inbox"] for c, _ in moves))
        self.assertTrue(all(e.get("GH_TOKEN") == "t" for _, e in moves))

    def test_failed_falls_back_to_the_release_run_link(self):
        run_cmd, calls = self._make_runner(prs=PRS[:1])
        with mock.patch.dict(os.environ, {"AGENT_GH_TOKEN": "t"}):
            rcb.finish_failed("o/r", "", "https://example/runs/8", "x", run_cmd=run_cmd, tools_dir=TOOLS_DIR)
        pr_comments = [c for c, _ in calls if c[:3] == ["gh", "pr", "comment"]]
        self.assertIn("https://example/runs/8", pr_comments[0][-1])

    def test_failed_without_board_token_warns_instead_of_moving(self):
        run_cmd, calls = self._make_runner(prs=PRS[:1])
        with mock.patch.dict(os.environ, {}, clear=True):
            self.assertEqual(rcb.finish_failed("o/r", "https://example/runs/9", "", "x",
                                               run_cmd=run_cmd, tools_dir=TOOLS_DIR), 0)
        self.assertEqual([c for c, _ in calls if any("agent-board.sh" in a for a in c)], [])
        pr_comments = [c for c, _ in calls if c[:3] == ["gh", "pr", "comment"]]
        self.assertIn("AGENT_GH_TOKEN is not set", pr_comments[0][-1])

    def test_failed_sanitizes_the_step(self):
        run_cmd, calls = self._make_runner(prs=PRS[:1])
        with mock.patch.dict(os.environ, {"AGENT_GH_TOKEN": "t"}):
            rcb.finish_failed("o/r", "https://example/runs/9", "", "a\nb `c`", run_cmd=run_cmd, tools_dir=TOOLS_DIR)
        pr_comments = [c for c, _ in calls if c[:3] == ["gh", "pr", "comment"]]
        self.assertIn("a b 'c'", pr_comments[0][-1])

    def test_failed_without_linked_issue_comments_only_on_the_pr(self):
        prs = [dict(PRS[0], body="No issue reference here.")]
        run_cmd, calls = self._make_runner(prs=prs)
        with mock.patch.dict(os.environ, {"AGENT_GH_TOKEN": "t"}):
            self.assertEqual(rcb.finish_failed("o/r", "https://example/runs/9", "", "x",
                                               run_cmd=run_cmd, tools_dir=TOOLS_DIR), 0)
        self.assertEqual([c for c, _ in calls if c[:3] == ["gh", "issue", "comment"]], [])
        self.assertEqual([c for c, _ in calls if any("agent-board.sh" in a for a in c)], [])

    def test_unparseable_pr_list_raises(self):
        def run_cmd(cmd, env=None):
            return 0, "not json"

        with self.assertRaises(RuntimeError):
            rcb.labeled_prs("o/r", run_cmd=run_cmd)


if __name__ == "__main__":
    unittest.main()
