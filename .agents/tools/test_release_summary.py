import importlib.util
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("release_summary", Path(__file__).with_name("release-summary.py"))
rs = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rs)

REPO = "rzvdaniel/automaton"
PREV_TAG = "server-v0.2.199"
TAG = "server-v0.2.200"
TAG_SHA = "8c4b0163d1f5c533a6125731175bf169264897a3"
AFTER_SHA = "f4bc3ba861f91ef80992b1c3b56da36cece415cd"


class FakeSummaryClient:
    def __init__(self):
        self.releases = [
            {"tag_name": TAG, "draft": False, "prerelease": False},
            {"tag_name": PREV_TAG, "draft": False, "prerelease": False},
        ]
        self.compare_commits = [
            {"sha": TAG_SHA, "commit": {"message": "Refresh checkout (#1871) (#1872)"}},
        ]
        self.issues = {
            1871: {"number": 1871, "title": "Refresh checkout", "state": "closed", "html_url": f"https://github.com/{REPO}/issues/1871", "labels": [{"name": "verified"}]},
            1884: {"number": 1884, "title": "Security headers", "state": "closed", "html_url": f"https://github.com/{REPO}/issues/1884", "labels": []},
        }
        self.prs = [
            {"number": 1872, "title": "Refresh checkout (#1871)", "body": "Closes #1871.", "merged_at": "2026-11-28T05:00:00Z", "merge_commit_sha": TAG_SHA},
            {"number": 1885, "title": "Security headers (#1884)", "body": "Closes #1884.", "merged_at": "2026-11-28T09:00:00Z", "merge_commit_sha": AFTER_SHA},
        ]
        self.events = {}
        self.artifacts = {1871: [{"name": "proof", "number": 1}], 1884: []}
        self.install_runs = [{"head_sha": TAG_SHA, "status": "completed", "conclusion": "success", "html_url": "https://run/ic"}]
        self.pinned = [
            {"issue": {"number": 1236, "title": "Plan", "state": "CLOSED", "url": "u0", "author": {"login": "rzvdaniel"}}},
            {"issue": {"number": 1900, "title": "Release 0.2.199", "state": "OPEN", "url": "u1900", "author": {"login": "rzvdaniel-bot"}}},
        ]
        self.existing_release_issue = None
        self.created = []
        self.pinned_calls = []
        self.unpinned_calls = []
        self.posted_comments = []
        self.updated_comments = []
        self.existing_comments = []

    def api(self, path: str):
        if path == f"repos/{REPO}/git/ref/tags/{TAG}":
            return {"object": {"type": "commit", "sha": TAG_SHA}}
        if path.startswith(f"repos/{REPO}/releases"):
            return self.releases
        if path == f"repos/{REPO}/compare/{PREV_TAG}...{TAG}":
            return {"commits": self.compare_commits}
        if path.startswith(f"repos/{REPO}/pulls?"):
            return self.prs
        if path.startswith(f"repos/{REPO}/issues/"):
            rest = path[len(f"repos/{REPO}/issues/"):]
            num = int(rest.split("/")[0].split("?")[0])
            if "/events" in rest:
                return self.events.get(num, [])
            if "/artifacts" in rest:
                return self.artifacts.get(num, [])
            return self.issues[num]
        if path.startswith(f"repos/{REPO}/actions/workflows/release-install-check.yml/runs"):
            return {"workflow_runs": self.install_runs}
        raise AssertionError(f"Unexpected api path: {path}")

    def project_items(self, owner: str, number: str):
        return self.items

    def graphql(self, query: str, **variables):
        return {"data": {"repository": {"pinnedIssues": {"nodes": self.pinned}}}}

    def find_issue_by_title(self, repo: str, title: str):
        return self.existing_release_issue

    def create_issue(self, repo: str, title: str, body: str):
        issue = {"number": 1901, "title": title, "state": "OPEN", "url": f"https://github.com/{repo}/issues/1901"}
        self.created.append(issue)
        return issue

    def reopen_issue(self, repo: str, number: int):
        self.reopened = getattr(self, "reopened", []) + [number]

    def pin_issue(self, repo: str, number: int):
        self.pinned_calls.append(number)

    def unpin_issue(self, repo: str, number: int):
        self.unpinned_calls.append(number)

    def list_comments(self, repo: str, number: int):
        return self.existing_comments

    def post_comment(self, repo: str, number: int, body: str):
        self.posted_comments.append((number, body))
        return {"id": 55}

    def update_comment(self, repo: str, comment_id: int, body: str):
        self.updated_comments.append((comment_id, body))
        return {"id": comment_id}


class ReleaseSummaryTests(unittest.TestCase):
    def test_ready_to_deploy_yes_and_pins_new_release_issue(self):
        c = FakeSummaryClient()
        summary, issue, body = rs.publish_summary(c, REPO, "rzvdaniel/17", "server-v0.2.200", run_url="https://run/v")
        self.assertTrue(summary["ready"])
        self.assertEqual(len(summary["verified"]), 1)
        self.assertEqual(issue["number"], 1901)
        self.assertEqual(c.unpinned_calls, [1900])
        self.assertEqual(c.pinned_calls, [1901])
        self.assertEqual(len(c.posted_comments), 1)
        self.assertIn("ready to deploy: yes", body)
        self.assertIn("### verified (1)", body)
        self.assertIn("### verified-partial (0)", body)
        self.assertIn("### failed (0)", body)
        self.assertIn("[proof](https://github.com/rzvdaniel/automaton/issues/1871)", body)

    def test_summary_on_a_closed_release_issue_leaves_it_closed(self):
        c = FakeSummaryClient()
        c.existing_release_issue = {"number": 1950, "title": "Release 0.2.200", "state": "CLOSED", "url": "u"}
        rs.publish_summary(c, REPO, "rzvdaniel/17", "server-v0.2.200")
        self.assertEqual(getattr(c, "reopened", []), [])
        self.assertEqual(c.pinned_calls, [])
        self.assertEqual(len(c.posted_comments), 1)

    def test_env_gap_and_not_spot_checked_are_non_blocking(self):
        c = FakeSummaryClient()
        c.issues[1871]["labels"] = [{"name": "verified-env-gap"}]
        summary = rs.collect_release_status(c, REPO, "rzvdaniel/17", "0.2.200")
        self.assertTrue(summary["ready"])
        self.assertEqual(len(summary["verified_env_gap"]), 1)

        c2 = FakeSummaryClient()
        c2.issues[1871]["labels"] = []
        summary2 = rs.collect_release_status(c2, REPO, "rzvdaniel/17", "0.2.200")
        self.assertTrue(summary2["ready"])
        self.assertEqual(len(summary2["not_spot_checked"]), 1)
        self.assertEqual(summary2["failed"], [])

    def test_failed_and_partial_are_listed_but_do_not_block(self):
        c = FakeSummaryClient()
        c.issues[1871]["labels"] = [{"name": "verified-partial"}]
        summary = rs.collect_release_status(c, REPO, "rzvdaniel/17", "0.2.200")
        self.assertTrue(summary["ready"])
        self.assertEqual(summary["ready_reason"], "")
        self.assertEqual(len(summary["verified_partial"]), 1)

        c2 = FakeSummaryClient()
        c2.issues[1871]["labels"] = [{"name": "verification-failed"}]
        summary2, _, body2 = rs.publish_summary(c2, REPO, "rzvdaniel/17", "0.2.200")
        self.assertTrue(summary2["ready"])
        self.assertEqual(len(summary2["failed"]), 1)
        self.assertEqual(summary2["failed"][0]["reason"], "verification-failed")
        self.assertIn("ready to deploy: yes", body2)
        self.assertIn("(not verified: #1871)", body2)
        self.assertIn("[#1871]", body2)

    def test_old_failed_label_before_the_merge_is_not_listed_but_a_new_one_is(self):
        label = lambda t: [{"event": "labeled", "label": {"name": "verification-failed"}, "created_at": t}]
        c = FakeSummaryClient()
        c.issues[1871]["labels"] = [{"name": "verification-failed"}]
        c.events[1871] = label("2026-11-20T00:00:00Z")
        summary = rs.collect_release_status(c, REPO, "rzvdaniel/17", "0.2.200")
        self.assertEqual(summary["failed"], [])
        c.events[1871] = label("2026-11-28T06:00:00Z")
        summary = rs.collect_release_status(c, REPO, "rzvdaniel/17", "0.2.200")
        self.assertEqual([e["number"] for e in summary["failed"]], [1871])

    def test_prod_harm_blocks_deploy(self):
        c = FakeSummaryClient()
        c.issues[1871]["labels"] = [{"name": "verification-failed"}, {"name": "prod-harm"}]
        summary, _, body = rs.publish_summary(c, REPO, "rzvdaniel/17", "0.2.200")
        self.assertFalse(summary["ready"])
        self.assertIn("1 prod-harm", summary["ready_reason"])
        self.assertEqual(len(summary["prod_harm"]), 1)
        self.assertEqual(len(summary["failed"]), 1)
        self.assertIn("ready to deploy: no (1 prod-harm)", body)
        self.assertIn("### prod-harm (1)", body)
        self.assertIn("[#1871]", body)

    def test_ready_to_deploy_no_when_verify_run_or_install_check_failed(self):
        c = FakeSummaryClient()
        summary = rs.collect_release_status(c, REPO, "rzvdaniel/17", "0.2.200", verify_outcome="failure")
        self.assertFalse(summary["ready"])
        self.assertIn("verification run failure", summary["ready_reason"])

        c2 = FakeSummaryClient()
        c2.install_runs[0]["conclusion"] = "failure"
        summary2 = rs.collect_release_status(c2, REPO, "rzvdaniel/17", "0.2.200")
        self.assertFalse(summary2["ready"])
        self.assertIn("install check failure", summary2["ready_reason"])

    def test_summary_shows_quick_and_full_install_check_from_a_later_commit(self):
        c = FakeSummaryClient()
        c.install_runs.insert(0, {"head_sha": AFTER_SHA, "display_title": "Release install check 0.2.200 full", "status": "completed", "conclusion": "failure", "html_url": "https://run/full"})
        summary, _, body = rs.publish_summary(c, REPO, "rzvdaniel/17", "0.2.200")
        self.assertTrue(summary["ready"])
        self.assertIn("(full check failure)", body)
        self.assertIn("- **Install check (quick):** [passed](https://run/ic)", body)
        self.assertIn("- **Install check (full):** [failure](https://run/full)", body)

    def test_full_check_not_run_and_other_version_ignored(self):
        c = FakeSummaryClient()
        c.install_runs.insert(0, {"head_sha": AFTER_SHA, "display_title": "Release install check 0.2.199 full", "status": "completed", "conclusion": "failure", "html_url": "https://run/old"})
        body = rs.render_summary_comment(rs.collect_release_status(c, REPO, "rzvdaniel/17", "0.2.200"), REPO)
        self.assertIn("- **Install check (full):** not run", body)
        self.assertNotIn("full check", body.split("###")[0])

    def test_finished_full_check_updates_the_posted_summary_only_in_its_lines(self):
        c = FakeSummaryClient()
        c.existing_release_issue = {"number": 1900, "title": "Release 0.2.200", "state": "OPEN", "url": "u"}
        _, _, old = rs.publish_summary(c, REPO, "rzvdaniel/17", "0.2.200", run_url="https://run/v")
        c.existing_comments = [{"id": 9, "body": old, "user": {"login": "rzvdaniel-bot"}, "author_association": "COLLABORATOR"}]
        c.install_runs.insert(0, {"head_sha": AFTER_SHA, "display_title": "Release install check 0.2.200 full", "status": "completed", "conclusion": "failure", "html_url": "https://run/full"})
        self.assertTrue(rs.update_install_check(c, REPO, "rzvdaniel/17", "0.2.200"))
        comment_id, new = c.updated_comments[-1]
        self.assertEqual(comment_id, 9)
        self.assertIn("(full check failure)**", new)
        self.assertIn("[failure](https://run/full)", new)
        self.assertIn("**Verify run:**", new)
        self.assertEqual(new.count("Install check ("), 2)

    def test_running_full_check_uses_the_passed_job_result(self):
        c = FakeSummaryClient()
        c.existing_release_issue = {"number": 1900, "title": "Release 0.2.200", "state": "OPEN", "url": "u"}
        _, _, old = rs.publish_summary(c, REPO, "rzvdaniel/17", "0.2.200", run_url="https://run/v")
        c.existing_comments = [{"id": 9, "body": old, "user": {"login": "rzvdaniel-bot"}, "author_association": "COLLABORATOR"}]
        c.install_runs.insert(0, {"head_sha": AFTER_SHA, "display_title": "Release install check 0.2.200 full", "status": "in_progress", "html_url": "https://run/full"})
        self.assertTrue(rs.update_install_check(c, REPO, "rzvdaniel/17", "0.2.200", full_override=("failure", "https://run/full")))
        new = c.updated_comments[-1][1]
        self.assertIn("(full check failure)**", new)
        self.assertNotIn("in progress", new)

    def test_waiting_for_usage_limit_shows_reset_time_and_is_not_ready(self):
        c = FakeSummaryClient()
        summary = rs.collect_release_status(c, REPO, "rzvdaniel/17", "0.2.200", verify_outcome="failure", limit_resets="18:50 UTC")
        body = rs.render_summary_comment(summary, REPO)
        self.assertFalse(summary["ready"])
        self.assertIn("ready to deploy: no (verification waiting for the usage limit, resets 18:50 UTC; then start Verify release by hand)", body)
        self.assertNotIn("ready to deploy: yes", body)

    def test_updates_existing_summary_comment_instead_of_duplicating(self):
        c = FakeSummaryClient()
        c.existing_release_issue = {"number": 1901, "title": "Release 0.2.200", "state": "OPEN", "url": f"https://github.com/{REPO}/issues/1901"}
        c.pinned.append({"issue": {"number": 1901, "title": "Release 0.2.200", "state": "OPEN"}})
        c.existing_comments = [
            {"id": 77, "body": "<!-- release-summary: 0.2.200 -->\nold", "user": {"login": "rzvdaniel-bot"}, "author_association": "COLLABORATOR"}
        ]
        rs.publish_summary(c, REPO, "rzvdaniel/17", "0.2.200")
        self.assertEqual(c.posted_comments, [])
        self.assertEqual(len(c.updated_comments), 1)
        self.assertEqual(c.updated_comments[0][0], 77)
        self.assertEqual(c.pinned_calls, [])

    def test_ignores_untrusted_issue_and_comment_marker(self):
        c = FakeSummaryClient()
        c.existing_release_issue = {"number": 1901, "title": "Release 0.2.200", "state": "OPEN", "url": f"https://github.com/{REPO}/issues/1901"}
        c.existing_comments = [
            {"id": 88, "body": "<!-- release-summary: 0.2.200 -->\nspoofed", "user": {"login": "random-user"}, "author_association": "NONE"}
        ]
        rs.publish_summary(c, REPO, "rzvdaniel/17", "0.2.200")
        self.assertEqual(c.updated_comments, [])
        self.assertEqual(len(c.posted_comments), 1)

        orig_run_cmd = rs.run_cmd
        calls = []

        def fake_run_cmd(args):
            calls.append(args)
            if "graphql" in args:
                return '{"data": {"repository": {"pinnedIssues": {"nodes": []}}}}'
            self.assertIn("--author", args)
            self.assertNotIn("authorAssociation", " ".join(args))
            if "rzvdaniel-bot" in args:
                return (
                    '[{"number": 2001, "title": "Release 0.2.200", "state": "OPEN", "url": "u1", "author": {"login": "random-user"}}, '
                    '{"number": 2002, "title": "Release 0.2.200", "state": "OPEN", "url": "u2", "author": {"login": "rzvdaniel-bot"}}]'
                )
            return "[]"

        try:
            rs.run_cmd = fake_run_cmd
            found = rs.SummaryClient("gh").find_issue_by_title(REPO, "Release 0.2.200")
            self.assertIsNotNone(found)
            self.assertEqual(found["number"], 2002)
        finally:
            rs.run_cmd = orig_run_cmd


if __name__ == "__main__":
    unittest.main()
