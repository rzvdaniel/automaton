import importlib.util
import os
import re
import subprocess
import sys
import unittest
from argparse import Namespace
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
spec = importlib.util.spec_from_file_location("release_card", os.path.join(HERE, "release-card.py"))
rc = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rc)
REPO = "rzvdaniel/automaton"


class FakeClient:
    def __init__(self):
        self.issues = {}
        self.moves = []
        self.closed = []
        self.comments = []
        self.next = 100

    def find_issue_by_title(self, repo, title):
        for n, i in self.issues.items():
            if i["title"] == title:
                return {"number": n, "title": title, "state": i["state"]}
        return None

    def create_issue(self, repo, title, body):
        self.next += 1
        self.issues[self.next] = {"title": title, "body": body, "state": "OPEN"}
        return {"number": self.next, "title": title, "state": "OPEN"}

    def reopen_issue(self, repo, n):
        self.issues[n]["state"] = "OPEN"

    def get_issue(self, repo, n):
        return {"body": self.issues[n]["body"], "state": self.issues[n]["state"]}

    def edit_body(self, repo, n, body):
        self.issues[n]["body"] = body

    def close_issue(self, repo, n):
        self.issues[n]["state"] = "CLOSED"
        self.closed.append(n)

    def unpin_if_pinned(self, repo, n):
        pass

    def comment(self, repo, n, body):
        self.comments.append((n, body))

    def open_release_issues(self, repo):
        return [{"number": n, "title": i["title"]} for n, i in self.issues.items() if i["state"] == "OPEN"]

    def move(self, repo, n, column):
        self.moves.append((n, column))

    def card(self, version):
        return next(n for n, i in self.issues.items() if i["title"] == f"Release {version}")

    def column(self, n):
        return [c for m, c in self.moves if m == n][-1]


def go(c, command, version="0.2.230", **kw):
    ns = Namespace(command=command, version=version, run_url=kw.pop("run_url", "https://r/1"), **kw)
    rc.run(c, REPO, ns)


def steps(c, version="0.2.230", **results):
    for k, r in results.items():
        go(c, "step", version, step=k.replace("_", "-"), result=r)


class ReleaseCardTests(unittest.TestCase):
    def test_start_puts_card_in_releasing_with_checklist(self):
        c = FakeClient()
        go(c, "start")
        n = c.card("0.2.230")
        self.assertEqual(c.column(n), "Releasing")
        body = c.issues[n]["body"]
        for label in rc.STEPS.values():
            self.assertIn(f"- [ ] {label}", body)

    def test_all_passed_moves_to_verify_ready_to_deploy(self):
        c = FakeClient()
        go(c, "start")
        steps(c, published="success", verification="success")
        self.assertEqual(c.column(c.card("0.2.230")), "Releasing")
        steps(c, full_check="success")
        n = c.card("0.2.230")
        self.assertEqual(c.column(n), "Verify")
        self.assertIn("ready to deploy", c.issues[n]["body"])
        self.assertIn("- [x] Full check ([run](https://r/1))", c.issues[n]["body"])

    def test_failed_or_cancelled_step_goes_to_inbox_naming_step(self):
        for result in ("failure", "cancelled"):
            c = FakeClient()
            go(c, "start")
            steps(c, published="success", verification=result)
            n = c.card("0.2.230")
            self.assertEqual(c.column(n), "Inbox")
            self.assertIn("Test server verification", c.issues[n]["body"].splitlines()[1])

    def test_deploy_rows(self):
        c = FakeClient()
        go(c, "start")
        steps(c, published="success", verification="success", full_check="success")
        n = c.card("0.2.230")
        go(c, "deploy", result="started")
        self.assertEqual(c.column(n), "Releasing")
        self.assertIn("deploying", c.issues[n]["body"])
        go(c, "deploy", result="success")
        self.assertEqual(c.column(n), "Done")
        self.assertEqual(c.issues[n]["state"], "CLOSED")
        for result in ("failure", "cancelled"):
            c2 = FakeClient()
            go(c2, "start")
            go(c2, "deploy", result=result)
            self.assertEqual(c2.column(c2.card("0.2.230")), "Inbox")
            self.assertIn("deploy", c2.issues[c2.card("0.2.230")]["body"].splitlines()[1])

    def test_website_pending_is_not_fully_deployed(self):
        c = FakeClient()
        go(c, "start")
        go(c, "deploy", result="website-pending")
        n = c.card("0.2.230")
        self.assertEqual(c.column(n), "Inbox")
        self.assertIn("website not updated", c.issues[n]["body"])
        self.assertNotEqual(c.issues[n]["state"], "CLOSED")

    def test_newer_release_supersedes_older_undeployed_card(self):
        c = FakeClient()
        go(c, "start", "0.2.229")
        go(c, "start", "0.2.230")
        old = c.card("0.2.229")
        self.assertEqual(c.column(old), "Done")
        self.assertEqual(c.issues[old]["state"], "CLOSED")
        self.assertTrue(any(n == old and "superseded by 0.2.230" in b for n, b in c.comments))
        self.assertEqual(c.column(c.card("0.2.230")), "Releasing")
        go(c, "start", "0.2.231")
        self.assertEqual(c.issues[c.card("0.2.230")]["state"], "CLOSED")
        self.assertEqual(c.issues[c.card("0.2.231")]["state"], "OPEN")

    def test_deployed_closes_once_with_comment(self):
        c = FakeClient()
        go(c, "start", "0.2.228")
        go(c, "deploy", "0.2.228", result="success")
        go(c, "deploy", "0.2.228", result="success")
        n = c.card("0.2.228")
        self.assertEqual(c.issues[n]["state"], "CLOSED")
        self.assertEqual([b for m, b in c.comments if m == n], ["Closed: deployed to production."])

    def test_deployed_older_card_is_not_superseded_again(self):
        c = FakeClient()
        go(c, "start", "0.2.229")
        go(c, "deploy", "0.2.229", result="success")
        c.issues[c.card("0.2.229")]["state"] = "OPEN"
        go(c, "start", "0.2.230")
        self.assertEqual(len(c.comments), 1)

    def move_with_board_errors(self, *errors):
        calls, left = [], list(errors)

        def run_cmd(cmd):
            calls.append(cmd)
            if cmd[0] == "bash" and left:
                raise RuntimeError(left.pop(0))
            return ""

        failed = False
        with mock.patch.object(rc.rs, "run_cmd", run_cmd), mock.patch("time.sleep"):
            try:
                rc.CardClient("gh", "rzvdaniel/17", "agent-board.sh").move(REPO, 5, "Releasing")
            except RuntimeError:
                failed = True
        return failed, sum(cmd[0] == "bash" for cmd in calls)

    def test_a_card_the_board_does_not_list_yet_is_moved_a_little_later(self):
        missing = f"agent-board.sh move failed: card {REPO}#5 not on board"
        self.assertEqual(self.move_with_board_errors(missing, missing), (False, 3))
        self.assertEqual(self.move_with_board_errors(*[missing] * 50), (True, 10))

    def test_other_board_errors_are_not_retried(self):
        self.assertEqual(self.move_with_board_errors("HTTP 401"), (True, 1))

    def test_running_twice_does_not_duplicate_card_or_checklist(self):
        c = FakeClient()
        for _ in range(2):
            go(c, "start")
            steps(c, published="success")
        self.assertEqual(len(c.issues), 1)
        body = c.issues[c.card("0.2.230")]["body"]
        self.assertEqual(body.count("Published after the quick check"), 1)
        self.assertEqual(body.count(rc.MARKER), 1)

    def test_rerun_of_failed_step_recovers(self):
        c = FakeClient()
        go(c, "start")
        steps(c, published="success", verification="failure", full_check="success")
        steps(c, verification="success")
        self.assertEqual(c.column(c.card("0.2.230")), "Verify")


class PickerAndWorkflowTests(unittest.TestCase):
    def test_picker_ignores_card_in_releasing(self):
        script = os.path.join(HERE, "agent-board.sh")
        fake = (
            "#!/usr/bin/env bash\n"
            'case "$1 $2" in\n'
            ' "project item-list") printf "r1\\trzvdaniel/automaton\\t9\\tReleasing\\nv1\\trzvdaniel/automaton\\t8\\tVerify\\n" ;;\n'
            ' "workflow run") echo STARTED >> "$T/calls" ;;\n'
            "esac\n"
        )
        import tempfile
        with tempfile.TemporaryDirectory() as t:
            gh = os.path.join(t, "gh")
            with open(gh, "w") as f:
                f.write(fake)
            os.chmod(gh, 0o755)
            out = subprocess.run(["bash", script, "pick"], capture_output=True, text=True,
                                 env={**os.environ, "AGENT_GH": gh, "T": t}).stdout
            self.assertIn("no Ready card", out)
            self.assertFalse(os.path.exists(os.path.join(t, "calls")))

    def read(self, name):
        with open(os.path.join(ROOT, ".github", "workflows", name), encoding="utf-8") as f:
            return f.read()

    def test_workflows_call_the_card_step(self):
        release = self.read("server-release.yml")
        for needle in ("release-card.py start", "--step published"):
            self.assertIn(needle, release)
        self.assertIn("--step verification", self.read("verify-release.yml"))
        deploy = self.read("deploy-production.yml")
        self.assertIn("release-card.py deploy", deploy)
        for result in ("started", "success", "website-pending", "failure", "cancelled"):
            self.assertIn(result, deploy)

    def test_full_check_waits_for_the_nightly_then_shows_its_result(self):
        c = FakeClient()
        go(c, "start")
        body = c.issues[c.card("0.2.230")]["body"]
        self.assertIn("- [ ] Full check (waiting for the nightly check)", body)
        go(c, "step", step="full-check", result="success", run_url="https://r/nightly")
        body = c.issues[c.card("0.2.230")]["body"]
        self.assertIn("- [x] Full check ([run](https://r/nightly))", body)
        self.assertNotIn("waiting for the nightly", body)

    def test_release_workflow_starts_no_full_check(self):
        release = self.read("server-release.yml")
        self.assertNotIn("depth=full", release)
        self.assertNotIn("full-check", release)
        self.assertIn("--step full-check", self.read("release-install-check.yml"))


if __name__ == "__main__":
    unittest.main()
