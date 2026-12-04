import importlib.util
import json
import pathlib
import unittest
from unittest import mock

TOOLS_DIR = pathlib.Path(__file__).parent
spec = importlib.util.spec_from_file_location("icf", TOOLS_DIR / "install-check-finish.py")
icf = importlib.util.module_from_spec(spec)
spec.loader.exec_module(icf)


class InstallCheckFinishTests(unittest.TestCase):
    def _make_runner(self, pr_list, merge_rc=0, merge_out="MERGE GATE: PASS", jobs_data=None, board_rc=0):
        calls = []

        def run_cmd(cmd):
            calls.append(cmd)
            if cmd[:3] == ["gh", "pr", "list"]:
                return 0, json.dumps(pr_list)
            if len(cmd) >= 2 and cmd[1].endswith("merge-gate.py"):
                return merge_rc, merge_out
            if cmd[:3] == ["gh", "run", "view"]:
                return 0, json.dumps(jobs_data or {"jobs": []})
            if any("agent-board.sh" in a for a in cmd):
                return board_rc, ""
            return 0, ""

        return run_cmd, calls

    def test_green_merges_through_gate_without_requeue(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel"}}]
        run_cmd, calls = self._make_runner(prs, merge_rc=0)

        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-async-install-check",
            conclusion="success",
            run_id="999",
            run_url="https://github.com/rzvdaniel/automaton/actions/runs/999",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )

        self.assertEqual(rc, 0)
        merge_calls = [c for c in calls if len(c) >= 2 and c[1].endswith("merge-gate.py")]
        self.assertEqual(len(merge_calls), 1)
        self.assertIn("--merge", merge_calls[0])
        self.assertIn("42", merge_calls[0])
        board_calls = [c for c in calls if any("agent-board.sh" in a for a in c)]
        self.assertEqual(board_calls, [])
        pr_comments = [c for c in calls if c[:3] == ["gh", "pr", "comment"]]
        issue_comments = [c for c in calls if c[:3] == ["gh", "issue", "comment"]]
        self.assertEqual(len(pr_comments), 1)
        self.assertEqual(len(issue_comments), 1)
        self.assertIn("merged through the gate", issue_comments[0][-1])

    def test_green_waiting_only_on_reviews_returns_zero_with_comment(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel"}}]
        out = ("FAIL  security: a high-tier change needs a separate review\n"
               "PASS  install-check: branch run 1 passed on the final commit\n"
               "MERGE GATE: FAIL (tier high, PR 42)")
        run_cmd, calls = self._make_runner(prs, merge_rc=1, merge_out=out)
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton", branch="agent/1932-x", conclusion="success",
            run_id="999", run_url="https://example/runs/999", run_cmd=run_cmd, tools_dir=TOOLS_DIR)
        self.assertEqual(rc, 0)
        self.assertEqual([c for c in calls if any("agent-board.sh" in a for a in c)], [])
        pr_comments = [c for c in calls if c[:3] == ["gh", "pr", "comment"]]
        self.assertEqual(len(pr_comments), 1)
        self.assertIn("still waiting for", pr_comments[0][-1])
        self.assertIn("security", pr_comments[0][-1])

    def test_green_with_wait_rows_returns_zero_with_comment(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel"}}]
        out = ("WAIT  security: a high-tier change needs a separate review\n"
               "PASS  install-check: branch run 1 passed on the final commit\n"
               "MERGE GATE: WAITING FOR REVIEW (tier high, PR 42)")
        run_cmd, calls = self._make_runner(prs, merge_rc=3, merge_out=out)
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton", branch="agent/1932-x", conclusion="success",
            run_id="999", run_url="https://example/runs/999", run_cmd=run_cmd, tools_dir=TOOLS_DIR)
        self.assertEqual(rc, 0)
        self.assertEqual([c for c in calls if any("agent-board.sh" in a for a in c)], [])
        pr_comments = [c for c in calls if c[:3] == ["gh", "pr", "comment"]]
        self.assertEqual(len(pr_comments), 1)
        self.assertIn("still waiting for", pr_comments[0][-1])
        self.assertIn("security", pr_comments[0][-1])

    def test_green_when_gate_fails_does_not_requeue(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel"}}]
        run_cmd, calls = self._make_runner(prs, merge_rc=1, merge_out="FAIL  review: none")

        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-async-install-check",
            conclusion="success",
            run_id="999",
            run_url="https://github.com/rzvdaniel/automaton/actions/runs/999",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )

        self.assertEqual(rc, 1)
        board_calls = [c for c in calls if any("agent-board.sh" in a for a in c)]
        self.assertEqual(board_calls, [])
        pr_comments = [c for c in calls if c[:3] == ["gh", "pr", "comment"]]
        self.assertEqual(len(pr_comments), 1)
        self.assertIn("FAIL  review: none", pr_comments[0][-1])

    def test_red_stops_card_in_inbox_and_quotes_failing_step(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel-bot"}}]
        jobs = {
            "jobs": [
                {
                    "name": "install-check",
                    "conclusion": "failure",
                    "steps": [
                        {"name": "Provision server", "conclusion": "success"},
                        {"name": "Fresh install smoke", "conclusion": "failure"},
                    ],
                }
            ]
        }
        run_cmd, calls = self._make_runner(prs, jobs_data=jobs)

        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-async-install-check",
            conclusion="failure",
            run_id="1001",
            run_url="https://github.com/rzvdaniel/automaton/actions/runs/1001",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )

        self.assertEqual(rc, 0)
        merge_calls = [c for c in calls if len(c) >= 2 and c[1].endswith("merge-gate.py")]
        self.assertEqual(merge_calls, [])
        board_calls = [c for c in calls if any("agent-board.sh" in a for a in c)]
        self.assertEqual(len(board_calls), 1)
        self.assertEqual(board_calls[0][2:], ["move", "rzvdaniel/automaton", "1932", "Inbox"])
        issue_comments = [c for c in calls if c[:3] == ["gh", "issue", "comment"]]
        self.assertEqual(len(issue_comments), 1)
        self.assertIn("Fresh install smoke (failure)", issue_comments[0][-1])
        self.assertIn("https://github.com/rzvdaniel/automaton/actions/runs/1001", issue_comments[0][-1])
        self.assertIn("Moved #1932 to Inbox.", issue_comments[0][-1])

    def test_red_starts_no_agent_run_and_no_install_check(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel-bot"}}]
        jobs = {
            "jobs": [
                {
                    "name": "install-check",
                    "conclusion": "failure",
                    "steps": [{"name": "Fresh install smoke", "conclusion": "failure"}],
                }
            ]
        }
        run_cmd, calls = self._make_runner(prs, jobs_data=jobs)

        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-async-install-check",
            conclusion="failure",
            run_id="1001",
            run_url="https://github.com/rzvdaniel/automaton/actions/runs/1001",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )

        self.assertEqual(rc, 0)
        # Nothing that starts an agent run or an install check: no workflow dispatch or re-run,
        # no board pick/kick, and no move back to Ready for agents (which kicks the pickup).
        workflow_runs = [c for c in calls if c[:3] == ["gh", "workflow", "run"]]
        reruns = [c for c in calls if c[:3] == ["gh", "run", "rerun"]]
        self.assertEqual(workflow_runs, [])
        self.assertEqual(reruns, [])
        for c in calls:
            if any("agent-board.sh" in a for a in c):
                self.assertNotIn("pick", c)
                self.assertNotIn("kick", c)
                self.assertNotIn("Ready for agents", c)

    def test_branch_without_open_pr_only_looks_up_pr(self):
        run_cmd, calls = self._make_runner([])
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="main",
            conclusion="success",
            run_id="1002",
            run_url="https://example.invalid/1002",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )
        self.assertEqual(rc, 0)
        self.assertEqual(len(calls), 1)  # only gh pr list

    def test_ignores_untrusted_pr_author(self):
        prs = [{"number": 99, "body": "Part of #1932", "author": {"login": "stranger"}}]
        run_cmd, calls = self._make_runner(prs)
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-evil",
            conclusion="success",
            run_id="1003",
            run_url="https://example.invalid/1003",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )
        self.assertEqual(rc, 0)
        self.assertEqual(len(calls), 1)  # only gh pr list

    def test_ignores_cancelled_run(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel"}, "headRefOid": "aaa111"}]
        run_cmd, calls = self._make_runner(prs)
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-async-install-check",
            conclusion="cancelled",
            head_sha="aaa111",
            run_id="1004",
            run_url="https://example.invalid/1004",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )
        self.assertEqual(rc, 0)
        self.assertEqual(len(calls), 1)  # only gh pr list

    def test_ignores_stale_head_sha(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel"}, "headRefOid": "newsha222"}]
        run_cmd, calls = self._make_runner(prs)
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-async-install-check",
            conclusion="failure",
            head_sha="oldsha111",
            run_id="1005",
            run_url="https://example.invalid/1005",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )
        self.assertEqual(rc, 0)
        self.assertEqual(len(calls), 1)  # only gh pr list

    def test_ignores_cross_repository_pr(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel"}, "isCrossRepository": True}]
        run_cmd, calls = self._make_runner(prs)
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-async-install-check",
            conclusion="success",
            run_id="1006",
            run_url="https://example.invalid/1006",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )
        self.assertEqual(rc, 0)
        self.assertEqual(len(calls), 1)  # only gh pr list

    def test_red_returns_error_when_board_move_fails_and_sanitizes_step(self):
        prs = [{"number": 42, "body": "Part of #1932", "author": {"login": "rzvdaniel-bot"}, "headRefOid": "abc123"}]
        jobs = {
            "jobs": [
                {
                    "name": "check",
                    "conclusion": "failure",
                    "steps": [{"name": "Step\nwith `backticks`", "conclusion": "failure"}],
                }
            ]
        }
        run_cmd, calls = self._make_runner(prs, jobs_data=jobs, board_rc=2)
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton",
            branch="agent/1932-async-install-check",
            conclusion="failure",
            head_sha="abc123",
            run_id="1007",
            run_url="https://example.invalid/1007",
            run_cmd=run_cmd,
            tools_dir=TOOLS_DIR,
        )
        self.assertEqual(rc, 1)
        board_idx = next(i for i, c in enumerate(calls) if any("agent-board.sh" in a for a in c))
        comment_idx = next(i for i, c in enumerate(calls) if c[:3] == ["gh", "issue", "comment"])
        self.assertLess(board_idx, comment_idx)
        comment_body = calls[comment_idx][-1]
        self.assertIn("Failed to move #1932 to Inbox (exit 2).", comment_body)
        self.assertIn("`check: Step with 'backticks' (failure)`", comment_body)

    def test_non_agent_branch_with_open_pr_merges_through_gate(self):
        prs = [{"number": 1926, "body": "Part of #1909", "author": {"login": "rzvdaniel"}}]
        run_cmd, calls = self._make_runner(prs, merge_rc=0)
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton", branch="feat/1909-release-install-api-checks",
            conclusion="success", run_id="1", run_url="https://example/runs/1",
            run_cmd=run_cmd, tools_dir=TOOLS_DIR)
        self.assertEqual(rc, 0)
        merges = [c for c in calls if len(c) >= 2 and c[1].endswith("merge-gate.py")]
        self.assertEqual(len(merges), 1)
        self.assertIn("1926", merges[0])
        self.assertIn("--merge", merges[0])

    def test_non_agent_branch_without_pr_is_noop(self):
        run_cmd, calls = self._make_runner([])
        rc = icf.finish_install_check(
            repo="rzvdaniel/automaton", branch="feat/no-pr", conclusion="success",
            run_id="1", run_url="https://example/runs/1", run_cmd=run_cmd, tools_dir=TOOLS_DIR)
        self.assertEqual(rc, 0)
        self.assertEqual([c for c in calls if len(c) >= 2 and c[1].endswith("merge-gate.py")], [])

    def _finish(self, conclusion, runs=(), merge_rc=0, body="Part of #1932", state="OPEN", board_rc=0):
        marker = [{"author": {"login": "rzvdaniel-bot"}, "body": "<!-- automaton-deferred abc run=77 -->"}]
        pr = {"number": 42, "body": body, "author": {"login": "rzvdaniel"}, "headRefOid": "abc",
              "comments": marker, "state": state}
        inner, calls = self._make_runner([pr], merge_rc=merge_rc, merge_out="FAIL  review: the main review asks for changes",
                                         board_rc=board_rc)

        def run_cmd(cmd):
            if cmd[:3] == ["gh", "run", "list"]:
                calls.append(cmd)
                return 0, json.dumps(list(runs))
            return inner(cmd)

        rc = icf.finish_install_check(
            repo="o/r", branch="agent/1932-x", conclusion=conclusion, head_sha="abc", run_id="5",
            run_url="https://example/runs/5", run_cmd=run_cmd, tools_dir=TOOLS_DIR)
        moves = [c[-1] for c in calls if "move" in c]
        self.assertEqual({c[-2] for c in calls if "move" in c} - {"1932"}, set())
        return rc, moves, calls

    def test_deferred_green_merges_and_moves_done(self):
        rc, moves, _ = self._finish("success")
        self.assertEqual((rc, moves), (0, ["Done"]))

    def test_deferred_green_with_failing_gate_goes_to_inbox_with_reason(self):
        rc, moves, calls = self._finish("success", merge_rc=1)
        self.assertEqual((rc, moves), (0, ["Inbox"]))
        comment = [c for c in calls if c[:3] == ["gh", "issue", "comment"]][0][-1]
        self.assertIn("asks for changes", comment)

    def test_deferred_cancelled_goes_to_inbox_without_rerun(self):
        rc, moves, calls = self._finish("cancelled")
        self.assertEqual((rc, moves), (0, ["Inbox"]))
        self.assertEqual([c for c in calls if c[:3] in (["gh", "run", "rerun"], ["gh", "workflow", "run"])], [])

    def test_another_running_check_of_the_head_means_no_verdict(self):
        for conclusion in ("success", "failure", "cancelled"):
            rc, moves, calls = self._finish(conclusion, runs=[{"databaseId": 6, "status": "queued"}])
            self.assertEqual((rc, moves), (0, []))
            self.assertEqual([c for c in calls if "comment" in c], [])

    def test_deferred_card_comes_from_the_branch_not_the_body(self):
        for body in ("Resolves #1932", "Part of #1800, Closes #1932"):
            self.assertEqual(self._finish("success", body=body)[:2], (0, ["Done"]))

    def test_deferred_failed_done_move_fails_the_job(self):
        rc, moves, calls = self._finish("success", board_rc=2)
        self.assertEqual((rc, moves), (1, ["Done"]))
        comment = [c for c in calls if c[:3] == ["gh", "issue", "comment"]][0][-1]
        self.assertIn("Failed to move #1932 to Done (exit 2).", comment)

    def test_deferred_pr_merged_or_closed_by_hand_is_settled(self):
        for state, column in (("MERGED", "Done"), ("CLOSED", "Inbox")):
            rc, moves, calls = self._finish("success", state=state)
            self.assertEqual((rc, moves), (0, [column]))
            self.assertEqual([c for c in calls if len(c) >= 2 and c[1].endswith("merge-gate.py")], [])

    def test_pr_lookup_error_is_retried_then_fails(self):
        calls = []

        def run_cmd(cmd):
            calls.append(cmd)
            return 1, "HTTP 502"

        with mock.patch.object(icf.time, "sleep"):
            rc = icf.finish_install_check(
                repo="o/r", branch="agent/1932-x", conclusion="success", run_id="5",
                run_url="https://example/runs/5", run_cmd=run_cmd, tools_dir=TOOLS_DIR)
        self.assertEqual((rc, len(calls)), (1, 3))


if __name__ == "__main__":
    unittest.main()
