import importlib.util
import os
import unittest

spec = importlib.util.spec_from_file_location("sweeper", os.path.join(os.path.dirname(__file__), "pr-sweeper.py"))
sweeper = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sweeper)

SHA = "abc123def456"
FAILED = [("Studio tests", "11")]


def decide(**kw):
    args = {"merge_state": "clean", "behind": False, "failed": [], "flying": False,
            "head_sha": SHA, "reran": None, "escalated": False}
    args.update(kw)
    return sweeper.decide(args["merge_state"], args["behind"], args["failed"], args["flying"],
                          args["head_sha"], args["reran"], args["escalated"])


class Decide(unittest.TestCase):
    def test_behind_without_failures_is_left_alone(self):
        self.assertEqual(decide(behind=True), ("nothing", "clean"))
        self.assertEqual(decide(behind=True, flying=True)[0], "nothing")
        self.assertEqual(decide(behind=True, flying=True, failed=FAILED)[0], "nothing")

    def test_behind_wins_over_failed_checks(self):
        # Updating reruns the suite anyway; the rerun would be on a stale commit.
        self.assertEqual(decide(behind=True, failed=FAILED)[0], "update")

    def test_first_failure_reruns(self):
        self.assertEqual(decide(failed=FAILED), ("rerun", "first failure on this commit"))

    def test_stale_marker_reruns_again(self):
        self.assertEqual(decide(failed=FAILED, reran="older-sha")[0], "rerun")

    def test_second_failure_escalates(self):
        action, _ = decide(failed=FAILED, reran=SHA)
        self.assertEqual(action, "escalate")

    def test_second_failure_twice_escalates_once(self):
        self.assertEqual(decide(failed=FAILED, reran=SHA, escalated=True)[0], "nothing")

    def test_conflict_escalates(self):
        self.assertEqual(decide(merge_state="dirty", behind=True)[0], "conflict")

    def test_conflict_twice_escalates_once(self):
        self.assertEqual(decide(merge_state="dirty", escalated=True)[0], "nothing")

    def test_clean_is_nothing(self):
        self.assertEqual(decide(), ("nothing", "clean"))

    def test_running_checks_wait(self):
        self.assertEqual(decide(failed=FAILED, flying=True)[0], "nothing")
        self.assertEqual(decide(flying=True)[0], "nothing")

    def test_unknown_mergeability_waits(self):
        self.assertEqual(decide(merge_state="unknown", failed=FAILED)[0], "nothing")
        self.assertEqual(decide(merge_state=None, behind=True)[0], "nothing")


class AgentFilter(unittest.TestCase):
    def pr(self, **kw):
        base = {"state": "OPEN", "isCrossRepository": False, "author": {"login": "rzvdaniel-bot"},
                "headRefName": "agent/2075-pr-sweeper"}
        base.update(kw)
        return base

    def test_agent_pr_matches(self):
        self.assertTrue(sweeper.is_agent_pr(self.pr()))
        self.assertTrue(sweeper.is_agent_pr(self.pr(author={"login": "rzvdaniel"})))

    def test_closed_cross_repo_other_author_or_branch_skipped(self):
        self.assertFalse(sweeper.is_agent_pr(self.pr(state="MERGED")))
        self.assertFalse(sweeper.is_agent_pr(self.pr(isCrossRepository=True)))
        self.assertFalse(sweeper.is_agent_pr(self.pr(author={"login": "app/dependabot"})))
        self.assertFalse(sweeper.is_agent_pr(self.pr(author={"login": "rzvdaniel-warden"})))
        self.assertFalse(sweeper.is_agent_pr(self.pr(headRefName="fix-typo")))


class LinkedIssue(unittest.TestCase):
    def test_branch_prefix_first(self):
        self.assertEqual(sweeper.linked_issue("agent/2075-pr-sweeper", "Closes #1"), "2075")

    def test_body_reference_fallback(self):
        self.assertEqual(sweeper.linked_issue("agent/sweeper-probe", "Part of #2075"), "2075")
        self.assertEqual(sweeper.linked_issue("agent/x", "Refs #12, #13"), "12")

    def test_none(self):
        self.assertIsNone(sweeper.linked_issue("agent/sweeper-probe", "no reference here"))


def run(name, status="completed", conclusion="failure", url=""):
    return {"name": name, "status": status, "conclusion": conclusion,
            "html_url": url or f"https://github.com/o/r/actions/runs/99/job/1"}


class FailedChecks(unittest.TestCase):
    def test_failures_kept_with_run_id(self):
        self.assertEqual(sweeper.failed_checks([run("Studio tests"), run("Docs", conclusion="timed_out")]),
                         [("Docs", "99"), ("Studio tests", "99")])

    def test_merge_gate_and_non_failures_ignored(self):
        runs = [run("merge-gate"), run("A", conclusion="success"), run("B", conclusion="cancelled"),
                run("C", conclusion="skipped"), run("D", conclusion="action_required"),
                run("E", status="in_progress", conclusion=None)]
        self.assertEqual(sweeper.failed_checks(runs), [])

    def test_external_check_without_run_id_kept(self):
        self.assertEqual(sweeper.failed_checks([run("LGTM", url="https://example.com/x")]),
                         [("LGTM", None)])

    def test_duplicate_suite_entries_deduped(self):
        self.assertEqual(sweeper.failed_checks([run("merge-gate"), run("X"), run("X")]), [("X", "99")])

    def test_in_flight(self):
        self.assertTrue(sweeper.in_flight([run("X", status="in_progress", conclusion=None)]))
        self.assertTrue(sweeper.in_flight([run("X", status="queued", conclusion=None)]))
        self.assertFalse(sweeper.in_flight([run("X")]))
        self.assertFalse(sweeper.in_flight([]))


class Markers(unittest.TestCase):
    def test_reran_sha_finds_last(self):
        bodies = ["<!-- pr-sweeper: reran aaa -->", "nothing", "<!-- pr-sweeper: reran bbb2 -->"]
        self.assertEqual(sweeper.reran_sha(bodies), "bbb2")

    def test_reran_sha_none(self):
        self.assertIsNone(sweeper.reran_sha([]))
        self.assertIsNone(sweeper.reran_sha(["no marker"]))

    def test_escalated_marker_roundtrip(self):
        marker = sweeper.escalated_marker(SHA, "checks")
        self.assertIn(SHA, marker)
        self.assertIn("checks", marker)


class SweepPr(unittest.TestCase):
    def sweep(self, comments):
        reruns = []
        runs = [{"name": n, "status": "completed", "conclusion": "failure",
                 "html_url": f"https://github.com/o/r/actions/runs/123/job/{i}"} for i, n in enumerate(["A", "B"])]

        def api(path, *extra):
            if "comments" in path:
                return [comments]
            if "check-runs" in path:
                return {"check_runs": runs}
            if "compare" in path:
                return {"behind_by": 0}
            return {"mergeable_state": "clean"}

        def gh(*args):
            if args[:2] == ("run", "rerun"):
                reruns.append(args[2])
            return ""

        orig = sweeper.api, sweeper.gh
        sweeper.api, sweeper.gh = api, gh
        try:
            result = sweeper.sweep_pr("o/r", {"number": 1, "headRefName": "agent/1-x", "headRefOid": SHA}, True)
        finally:
            sweeper.api, sweeper.gh = orig
        return result, reruns

    def test_two_failed_jobs_in_one_run_rerun_once(self):
        result, reruns = self.sweep([])
        self.assertEqual(result, "")
        self.assertEqual(reruns, ["123"])

    def test_marker_from_stranger_is_ignored(self):
        fake = {"body": f"<!-- pr-sweeper: reran {SHA} -->", "user": {"login": "stranger"}}
        _, reruns = self.sweep([fake])
        self.assertEqual(reruns, ["123"])


if __name__ == "__main__":
    unittest.main()
