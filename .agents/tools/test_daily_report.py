import contextlib, importlib.util, io, json, pathlib, unittest, datetime as dt

spec = importlib.util.spec_from_file_location("dr", pathlib.Path(__file__).parent / "daily-report.py")
dr = importlib.util.module_from_spec(spec); spec.loader.exec_module(dr)

NOW = dt.datetime(2026, 12, 9, 6, 0, tzinfo=dt.timezone.utc)
SECRET_TITLE = "SECRET-TITLE-XYZ"


class Fake:
    def __init__(self, reports=None, broken=(), empty=False, unreadable_annotations=False):
        self.unreadable_annotations = unreadable_annotations
        self.reports = reports if reports is not None else []
        self.broken = broken
        self.empty = empty
        main = {"headBranch": "main", "event": "schedule"}
        self.fails = [{"url": "ru%d" % n, "createdAt": "2026-12-09T0%d:00:00Z" % n, "databaseId": 10 + n, **main} for n in (1, 2)]
        self.passes = [{"url": "ok", "createdAt": "2026-12-09T05:00:00Z", "databaseId": 30, **main}]
        self.deploys = []
        self.findings = []
        self.calls = []
        self.created = []
        self.closed = []

    def __call__(self, args, stdin=None):
        self.calls.append(args)
        key = " ".join(args)
        for b in self.broken:
            if b in key:
                raise dr.Unreadable()
        if args[:2] == ["issue", "create"]:
            self.created.append(stdin); return ""
        if args[:2] == ["issue", "close"]:
            self.closed.append(args[2]); return ""
        if args[:2] == ["issue", "list"] and "Full scan finding" in key:
            return json.dumps(self.findings)
        if "automaton-reports" in key and args[:2] == ["issue", "list"]:
            return json.dumps(self.reports)
        if args[0] == "project":
            items = [] if self.empty else [{"status": "Inbox", "content": {"type": "Issue", "number": 5, "title": SECRET_TITLE, "url": "u5"}},
                                           {"status": "Inbox", "content": {"type": "Issue", "number": 7, "title": "SentBack", "url": "u7"}},
                                           {"status": "Inbox", "content": {"type": "Issue", "number": 8, "title": "FreshCard", "url": "u8"}},
                                           {"status": "Done", "content": {"type": "Issue", "number": 6, "title": "d", "url": "u6"}}]
            return json.dumps({"items": items})
        if args[:2] == ["release", "list"]:
            return json.dumps([] if self.empty else [
                {"tagName": "server-v0.2.228", "isDraft": False, "isPrerelease": False, "name": "x", "publishedAt": "2026-12-08T10:00:00Z"},
                {"tagName": "server-v0.2.227", "isDraft": False, "isPrerelease": False, "name": "x", "publishedAt": "2026-12-01T10:00:00Z"}])
        if args[:2] == ["run", "list"]:
            if "deploy-production.yml" in key:
                if "--status" in args:
                    return json.dumps([{"databaseId": 1}])
                return json.dumps(self.deploys)
            if self.empty or "--workflow Security full scan" not in key:
                return "[]"
            if "--status success" in key:
                return json.dumps(self.passes)
            return json.dumps(self.fails)
        if args[:2] == ["issue", "view"]:
            n = args[2]
            if n == "7":
                return json.dumps({"createdAt": "2026-01-01T00:00:00Z", "comments": [
                    {"author": {"login": "rzvdaniel-bot"}, "createdAt": "2026-12-09T01:00:00Z",
                     "body": "Moved to Inbox, it needs the owner: because @victim https://evil.example/x"},
                    {"author": {"login": "stranger"}, "createdAt": "2026-12-09T02:00:00Z", "body": "STRANGER-TEXT"}]})
            if n == "8":
                return json.dumps({"createdAt": "2026-12-09T03:00:00Z", "comments": []})
            return json.dumps({"createdAt": "2026-01-01T00:00:00Z", "comments": [
                {"author": {"login": "stranger"}, "createdAt": "2026-12-09T02:00:00Z", "body": "STRANGER-TEXT"}]})
        if args[:2] == ["api", args[1]]:
            if self.unreadable_annotations:
                raise dr.Unreadable()
            return json.dumps([{"annotation_level": "failure", "message": "could not allowlist this runner @bob https://x.example/y"}])
        if args[:2] == ["run", "view"]:
            if "deploy-production" not in key and args[2] != "1":
                if self.unreadable_annotations == "view":
                    raise dr.Unreadable()
                return json.dumps({"jobs": [{"name": "scan", "databaseId": 55, "conclusion": "failure",
                                             "steps": [{"name": "run the full scan", "conclusion": "failure"}]}]})
            return json.dumps({"jobs": [{"name": "Deploy 0.2.227"}]})
        if args[:2] == ["issue", "list"]:
            if self.empty:
                return "[]"
            return json.dumps([{"number": 7, "title": "T", "url": "iu", "labels": [], "comments": [
                {"createdAt": "2026-12-09T01:00:00Z", "body": "Moved to Inbox, it needs the owner: because."}]}])
        if args[:2] == ["pr", "list"]:
            return json.dumps([] if self.empty else [
                {"number": 9, "title": "old", "url": "pu", "createdAt": "2026-12-01T00:00:00Z", "author": {"login": "x"}},
                {"number": 10, "title": "new", "url": "pu2", "createdAt": "2026-12-09T05:00:00Z", "author": {"login": "x"}},
                {"number": 11, "title": "bump", "url": "pu3", "createdAt": "2026-12-01T00:00:00Z", "author": {"login": "app/dependabot"}}])
        raise AssertionError(key)


class T(unittest.TestCase):
    def report(self, setup=None, **kw):
        f = Fake(**kw)
        if setup:
            setup(f)
        self.assertEqual(dr.run(f, "o/r", "o/automaton-reports", "o/17", "owner", NOW), "created")
        return f, f.created[0]

    def test_waiting_package_updates_have_their_own_section(self):
        _, body = self.report()
        ours, updates = body.split("## Package updates waiting")
        self.assertIn("(pu3) (open since 2026-12-01)", updates)
        self.assertNotIn("(pu3)", ours)
        self.assertIn("(pu)", ours)

    def test_no_package_updates_no_section(self):
        _, body = self.report(empty=True)
        self.assertNotIn("Package updates waiting", body)

    def test_verdict_line_first(self):
        f, body = self.report()
        self.assertEqual(body.split("\n")[0], "@owner Wed 9 Dec: all good on main and production (0.2.227). 2 cards wait for you.")

    def test_verdict_says_what_is_broken(self):
        f, body = self.report(lambda f: setattr(f, "passes", []))
        self.assertIn("1 problem on main or production", body.split("\n")[0])
        self.assertIn("No run has passed since.", body)

    def test_needs_you_plain_reasons_and_older_count(self):
        f, body = self.report()
        needs = body.split("## Needs you")[1].split("## ")[0]
        self.assertIn("SentBack](u7): Moved to Inbox, it needs the owner: because victim", needs)
        self.assertNotIn("@victim", body)
        self.assertNotIn("evil.example", body)
        self.assertIn("FreshCard", needs)
        self.assertIn("Also 1 older cards in", needs)
        self.assertIn("Release [0.2.228]", needs)
        self.assertNotIn("STRANGER-TEXT", body)
        self.assertNotIn(SECRET_TITLE, needs)

    def test_reason_is_one_whole_sentence_never_cut(self):
        self.assertEqual(dr.reason_sentence("It failed review. Second sentence."), "It failed review.")
        self.assertEqual(dr.reason_sentence("x" * 300), "")

    def test_failure_with_later_passing_run(self):
        f, body = self.report()
        problems = body.split("## Problems")[1].split("## ")[0]
        self.assertIn("scan, step 'run the full scan' failed: could not allowlist this runner bob (2 runs). A later run passed.", problems)
        self.assertIn("[Latest failed run](ru2)", problems)
        self.assertNotIn("@bob", body)
        self.assertNotIn("x.example", body)

    def test_branch_runs_grouped_apart_from_main(self):
        def setup(f):
            f.fails = [{"url": "b%d" % n, "createdAt": "2026-12-09T0%d:00:00Z" % n, "databaseId": 20 + n,
                        "headBranch": "agent/1", "event": "workflow_dispatch"} for n in (1, 2, 3)]
        f, body = self.report(setup)
        self.assertIn("Security full scan on branches: 3 failed, a later one passed.", body)
        self.assertIn("all good on main", body.split("\n")[0])
        self.assertNotIn("step 'run the full scan'", body)

    def finding(self, state, run="ru2", n=1):
        return {"title": "Full scan finding: x%d" % n, "state": state, "body": "Run: " + run}

    def test_failed_scan_with_findings_says_count_and_open(self):
        f, body = self.report(lambda f: setattr(f, "findings", [self.finding("OPEN", n=n) for n in range(3)] + [self.finding("CLOSED", n=9)]))
        problems = body.split("## Problems")[1].split("## ")[0]
        self.assertIn("Security full scan reported 4 findings, 3 still open.", problems)
        self.assertNotIn("step 'run the full scan'", problems)
        self.assertNotIn("x1", body)
        self.assertIn("1 problem on main", body.split("\n")[0])

    def test_refound_open_finding_is_tied_to_failed_run_by_comment(self):
        f, body = self.report(lambda f: setattr(f, "findings", [{**self.finding("OPEN", run="old-run"), "comments": [{"body": "Found again. Run: ru2"}]}]))
        problems = body.split("## Problems")[1].split("## ")[0]
        self.assertIn("Security full scan reported 1 finding, 1 still open.", problems)
        self.assertNotIn("step 'run the full scan'", problems)

    def test_findings_all_closed_are_not_a_problem(self):
        f, body = self.report(lambda f: setattr(f, "findings", [self.finding("CLOSED")]))
        self.assertIn("reported 1 finding, 0 still open.", body)
        self.assertIn("all good on main", body.split("\n")[0])

    def test_later_passing_run_keeps_line_while_findings_open(self):
        def setup(f):
            f.findings = [self.finding("OPEN", run="old-run")]
        f, body = self.report(setup)
        self.assertIn("1 earlier finding still open.", body)
        self.assertIn("1 problem on main", body.split("\n")[0])

    def test_broken_run_still_shows_failed_step(self):
        f, body = self.report(lambda f: setattr(f, "findings", [self.finding("CLOSED", run="other")]))
        self.assertIn("step 'run the full scan' failed", body)
        self.assertNotIn("reported", body)

    def test_unreadable_failed_run_says_so(self):
        f, body = self.report(unreadable_annotations="view")
        self.assertIn(dr.UNREADABLE, body.split("## Problems")[1])

    def test_issue_list_is_collapsed(self):
        f, body = self.report()
        self.assertIn("Activity: 1 issues opened, 1 closed.", body)
        details = body.split("<details>")[1].split("</details>")[0]
        self.assertIn("Opened: [#7 T](iu)", details)

    def test_empty_sections_left_out(self):
        f, body = self.report(empty=True)
        for h in ("## Needs you", "## Problems", "## Shipped", "<details>", "Nothing in this section"):
            self.assertNotIn(h, body)
        self.assertIn("nothing waits for you", body)

    def test_unreadable_is_not_none(self):
        f, body = self.report(broken=("project item-list", "pr list"))
        self.assertIn(dr.UNREADABLE, body)
        self.assertIn("cards, pull requests", body)

    def test_verdict_not_all_good_when_runs_unreadable(self):
        f, body = self.report(broken=("run list", "project item-list"))
        first = body.split("\n")[0]
        self.assertNotIn("all good", first)
        self.assertNotIn("nothing waits", first)

    def test_window_starts_at_last_report(self):
        prev = [{"title": "Report 2026-12-05", "createdAt": "2026-12-05T06:00:03Z", "number": 3, "state": "OPEN"}]
        f, body = self.report(reports=prev)
        self.assertTrue(any("created:>=2026-12-05T06:00:03Z" in " ".join(c) for c in f.calls))
        self.assertEqual(f.closed, ["3"])

    def test_first_report_covers_one_day(self):
        f, body = self.report()
        self.assertTrue(any("created:>=2026-12-08T06:00:00Z" in " ".join(c) for c in f.calls))

    def test_second_run_same_day_adds_nothing(self):
        prev = [{"title": "Report 2026-12-09", "createdAt": "2026-12-09T06:00:03Z", "number": 4, "state": "OPEN"}]
        f = Fake(reports=prev)
        self.assertEqual(dr.run(f, "o/r", "o/automaton-reports", "o/17", "owner", NOW), "exists")
        self.assertEqual(f.created, [])
        self.assertEqual(f.closed, [])

    def test_output_has_no_report_text(self):
        out = io.StringIO()
        f = Fake()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(out):
            dr.main_result = dr.run(f, "o/r", "o/automaton-reports", "o/17", "owner", NOW)
            real = dr.cli_gh
            dr.cli_gh = f
            try:
                dr.main([])
            finally:
                dr.cli_gh = real
        self.assertNotIn(SECRET_TITLE, out.getvalue())
        self.assertNotIn("Moved to Inbox", out.getvalue())


if __name__ == "__main__":
    unittest.main()
