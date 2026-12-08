import contextlib, importlib.util, io, json, pathlib, unittest, datetime as dt

spec = importlib.util.spec_from_file_location("dr", pathlib.Path(__file__).parent / "daily-report.py")
dr = importlib.util.module_from_spec(spec); spec.loader.exec_module(dr)

NOW = dt.datetime(2026, 12, 9, 6, 0, tzinfo=dt.timezone.utc)
SECRET_TITLE = "SECRET-TITLE-XYZ"


class Fake:
    def __init__(self, reports=None, broken=(), empty=False):
        self.reports = reports if reports is not None else []
        self.broken = broken
        self.empty = empty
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
        if "automaton-reports" in key and args[:2] == ["issue", "list"]:
            return json.dumps(self.reports)
        if args[0] == "project":
            items = [] if self.empty else [{"status": "Inbox", "content": {"type": "Issue", "number": 5, "title": SECRET_TITLE, "url": "u5"}},
                                           {"status": "Done", "content": {"type": "Issue", "number": 6, "title": "d", "url": "u6"}}]
            return json.dumps({"items": items})
        if args[:2] == ["release", "list"]:
            return json.dumps([] if self.empty else [
                {"tagName": "server-v0.2.228", "isDraft": False, "isPrerelease": False, "name": "x", "publishedAt": "2026-12-08T10:00:00Z"},
                {"tagName": "server-v0.2.227", "isDraft": False, "isPrerelease": False, "name": "x", "publishedAt": "2026-12-01T10:00:00Z"}])
        if args[:2] == ["run", "list"]:
            if "deploy-production.yml" in key and "--status" in args:
                return json.dumps([{"databaseId": 1}])
            if self.empty:
                return "[]"
            return json.dumps([{"url": "ru", "displayTitle": "fail1", "conclusion": "success", "status": "completed", "createdAt": "x"}])
        if args[:2] == ["run", "view"]:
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
    def report(self, **kw):
        f = Fake(**kw)
        self.assertEqual(dr.run(f, "o/r", "o/automaton-reports", "o/17", "owner", NOW), "created")
        return f, f.created[0]

    def test_all_sections_in_order(self):
        f, body = self.report()
        pos = [body.index(f"## {n}.") for n in range(1, 6)]
        self.assertEqual(pos, sorted(pos))
        for s in ("@owner", SECRET_TITLE, "0.2.228", "Ready to deploy", "Moved to Inbox", "#9 old", "fail1"):
            self.assertIn(s, body)
        self.assertNotIn("0.2.227)", body.split("## 2.")[0])
        self.assertNotIn("#10 new", body)
        self.assertNotIn("bump", body)

    def test_empty_sections_say_so(self):
        f, body = self.report(empty=True)
        self.assertEqual(body.count("Nothing in this section."), 5)

    def test_unreadable_is_not_none(self):
        f, body = self.report(broken=("project item-list", "pr list"))
        self.assertIn(dr.UNREADABLE, body.split("## 1.")[1].split("## 2.")[0])
        self.assertIn(dr.UNREADABLE, body.split("## 5.")[1])
        self.assertNotIn(dr.UNREADABLE, body.split("## 2.")[1].split("## 3.")[0])

    def test_window_starts_at_last_report(self):
        prev = [{"title": "Report 2026-12-05", "createdAt": "2026-12-05T06:00:03Z", "number": 3, "state": "OPEN"}]
        f, body = self.report(reports=prev)
        self.assertIn("2026-12-05T06:00:03Z to", body)
        self.assertTrue(any("created:>=2026-12-05T06:00:03Z" in " ".join(c) for c in f.calls))
        self.assertEqual(f.closed, ["3"])

    def test_first_report_covers_one_day(self):
        f, body = self.report()
        self.assertIn("2026-12-08T06:00:00Z to", body)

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
