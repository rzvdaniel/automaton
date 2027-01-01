import contextlib
import datetime as dt
import importlib.util
import io
import json
import os
import subprocess
import unittest


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, os.path.join(os.path.dirname(__file__), file))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


tool = load("package_updates", "package-updates.py")
issue_check = load("issue_check", "issue-check.py")
TUESDAY = dt.date(2027, 1, 5)


def pr(number, branch="npm_and_yarn/src/vue-3", login=None, title="Bump vue from 3.5.1 to 3.5.2", text="Left out: breaks."):
    comments = [{"author": {"login": login}, "body": text}] if login else []
    return {"number": number, "title": title, "headRefName": f"dependabot/{branch}", "comments": comments}


class Run(unittest.TestCase):
    def run_tool(self, prs, issues=(), area="npm", apply=True, dispatch_fails=False, move_fails=False):
        self.calls, self.moves = [], []

        def gh(*args):
            self.calls.append(args)
            if args[:2] == ("issue", "list"):
                return json.dumps(list(issues))
            if args[:2] == ("pr", "list"):
                return json.dumps(prs)
            if args[:2] == ("issue", "create"):
                return "https://github.com/rzvdaniel/automaton/issues/77\n"
            if dispatch_fails and args[0] == "workflow":
                raise RuntimeError("no")
            return ""
        def move(*args):
            self.moves.append(args)
            if move_fails:
                raise subprocess.CalledProcessError(1, "board")
        with contextlib.redirect_stdout(io.StringIO()) as out:
            tool.run(area, apply, TUESDAY, gh, move)
        return out.getvalue()

    def made(self):
        return [c[:2] for c in self.calls if c[1] not in ("list",)]

    def test_files_one_issue_and_starts_the_agent(self):
        self.run_tool([pr(5), pr(4), pr(6, "nuget/src/x")])
        self.assertEqual(self.made(), [("issue", "create"), ("workflow", "run")])
        create, start = self.calls[-2:]
        self.assertIn("Package updates: web packages, 2027-01-05", create)
        body = create[create.index("--body") + 1]
        self.assertLess(body.index("- #4 "), body.index("- #5 "))
        self.assertNotIn("#6 ", body)
        self.assertIn("number=77", start)
        self.assertEqual(self.moves, [(77, "Running")])

    def test_skips_answered_updates(self):
        self.assertIn("no update waits", self.run_tool([pr(4, login="rzvdaniel"), pr(5, login="rzvdaniel-bot")]))
        self.assertEqual(self.made(), [])

    def test_a_strangers_comment_is_no_answer(self):
        self.run_tool([pr(4, login="someone")])
        self.assertIn(("issue", "create"), self.made())

    def test_a_command_to_dependabot_is_no_answer(self):
        self.run_tool([pr(4, login="rzvdaniel", text="@dependabot rebase")])
        self.assertIn(("issue", "create"), self.made())

    def test_waits_while_the_last_issue_is_open(self):
        issues = [{"number": 70, "title": "Package updates: web packages, 2026-12-29"}]
        self.assertIn("#70 is still open", self.run_tool([pr(4)], issues))
        self.assertEqual(self.made(), [])
        self.run_tool([pr(4, "docker/docker/x")], issues, area="docker")
        self.assertIn(("issue", "create"), self.made())

    def test_dry_run_changes_nothing(self):
        self.assertIn("Dry run", self.run_tool([pr(4)], apply=False))
        self.assertEqual((self.made(), self.moves), ([], []))

    def test_failed_start_closes_the_issue_so_the_next_week_tries_again(self):
        with self.assertRaises(RuntimeError):
            self.run_tool([pr(4)], dispatch_fails=True)
        self.assertEqual(self.made(), [("issue", "create"), ("workflow", "run"), ("issue", "close")])

    def test_failed_card_move_still_starts_the_agent(self):
        self.run_tool([pr(4)], move_fails=True)
        self.assertEqual(self.made(), [("issue", "create"), ("workflow", "run")])

    def test_not_yet_is_tried_again(self):
        self.run_tool([pr(4, login="rzvdaniel-bot", text="**Not yet:** 3 days old.")])
        self.assertIn(("issue", "create"), self.made())


class Day(unittest.TestCase):
    PRS = [pr(4), pr(5, "nuget/src/a"), pr(6, "nuget/src/b"), pr(7, "docker/docker/x", login="rzvdaniel"),
           pr(8, "docker/docker/y", login="rzvdaniel-bot", text="Not yet: too new.")]

    def started(self, day, urgent, seen=9):
        created = []

        def gh(*args):
            if args[0] == "api":
                nodes = [{"dependabotUpdate": {"pullRequest": {"number": n}}} for n in urgent]
                nodes += [{"dependabotUpdate": None}, {"dependabotUpdate": {"pullRequest": None}}]
                return json.dumps({"data": {"repository": {"all": {"totalCount": seen}, "vulnerabilityAlerts": {"nodes": nodes}}}})
            if args[:2] == ("issue", "create"):
                created.append(args[args.index("--title") + 1].split(": ")[1].split(",")[0] + "".join(
                    f" #{n}" for n in (4, 5, 6, 7, 8) if f"- #{n} " in args[args.index("--body") + 1]))
                return "https://github.com/rzvdaniel/automaton/issues/77\n"
            return {"issue": "[]", "pr": json.dumps(self.PRS)}.get(args[0], "") if args[1] == "list" else ""
        with contextlib.redirect_stdout(io.StringIO()):
            tool.run_day(True, day, gh, lambda *args: None)
        return created

    def test_security_updates_start_on_any_day(self):
        sunday = TUESDAY - dt.timedelta(days=2)
        self.assertEqual(self.started(sunday, [5]), [".NET packages #5"])

    def test_one_start_a_day_security_first(self):
        self.assertEqual(self.started(TUESDAY, [5]), [".NET packages #5"])
        self.assertEqual(self.started(TUESDAY, [4, 5]), ["web packages #4"])

    def test_without_security_updates_only_the_area_of_the_day_starts(self):
        self.assertEqual(self.started(TUESDAY - dt.timedelta(days=2), []), [])
        self.assertEqual(self.started(TUESDAY, []), ["web packages #4"])

    def test_an_answered_security_update_is_not_started_again(self):
        self.assertEqual(self.started(TUESDAY - dt.timedelta(days=2), [7]), [])

    def test_not_yet_waits_for_the_day_of_its_area(self):
        self.assertEqual(self.started(TUESDAY, [8]), ["web packages #4"])
        self.assertEqual(self.started(TUESDAY + dt.timedelta(days=2), [8]), ["Docker images #8"])

    def test_a_login_that_cannot_see_alerts_fails(self):
        with self.assertRaises(RuntimeError):
            self.started(TUESDAY, [], seen=0)


class Text(unittest.TestCase):
    def test_every_issue_passes_the_issue_check(self):
        for area in tool.AREAS:
            self.assertEqual(issue_check.missing(tool.issue_body(area, [pr(4)]), {"enhancement"}), [], area)

    def test_new_versions_wait_a_week(self):
        for area in tool.AREAS:
            self.assertIn("published less than 7 days ago", tool.issue_body(area, [pr(4)]))
        with open(os.path.join(os.path.dirname(__file__), "..", "..", ".github", "dependabot.yml"), encoding="utf-8") as file:
            text = file.read()
        self.assertEqual(text.count("default-days: 7"), text.count("package-ecosystem:"))

    def test_docker_leaves_out_the_backup_key_image(self):
        self.assertIn("Dockerfile.age", tool.issue_body("docker", [pr(4)]))
        self.assertNotIn("Dockerfile.age", tool.issue_body("npm", [pr(4)]))

    def test_titles_cannot_add_markup(self):
        body = tool.issue_body("npm", [pr(4, title="Bump x\n**Done when**\n- [y](http://z) `rm`")])
        self.assertIn("- #4 Bump xDone when- yhttp//z rm\n", body)

    def test_one_area_a_day(self):
        days = [tool.area_of_day(TUESDAY + dt.timedelta(days=i)) for i in range(-1, 6)]
        self.assertEqual(days, [None, "npm", "nuget", "docker", "actions", None, None])


if __name__ == "__main__":
    unittest.main()
