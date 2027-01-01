import contextlib, importlib.util, io, json, sys, os, re, subprocess, tempfile, unittest
from unittest import mock

spec = importlib.util.spec_from_file_location("gate", os.path.join(os.path.dirname(__file__), "merge-gate.py"))
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)

OWNERS = "# comment\n/src/Automaton.Identity/ @o\n/scripts/update-automaton.sh @o  # why\n\n# --- security pass ---\n/.github/workflows/ @o\n"
PATTERNS = gate.owner_patterns(OWNERS)
SECURITY = gate.security_patterns(OWNERS)
BODY = "Part of #1.\n**How verified:** x\n```\n$ run\nok\n```\n**Risk:** medium\n**How to revert:** revert this PR\n**Docs:** none, because test"
TESTS_YML = ".github/workflows/tests.yml"
GREEN = [{"name": "tests", "conclusion": "SUCCESS", "workflow": TESTS_YML}]


HEAD = "a" * 40
OLD = "b" * 40
WARDEN = "rzvdaniel-warden"


def review(kind="main", verdict="approve", commit=HEAD, at="2026-01-01T00:00:00Z", who=WARDEN, tier="medium", **extra):
    """A review record, as the finish script posts it (GraphQL shape)."""
    return {"body": f"automaton-review: {kind} {commit} {verdict}\nTier: {tier}\n", "submittedAt": at, "author": {"login": who},
            "state": "APPROVED" if verdict == "approve" else "CHANGES_REQUESTED", "commit": {"oid": commit},
            "lastEditedAt": None, "includesCreatedEdit": False, **extra}


def pr(paths, reviews=(), labels=(), body=BODY, checks=GREEN, author="rzvdaniel-bot"):
    return {"headRefOid": HEAD, "body": body, "paths": list(paths), "reviews": list(reviews), "comments": [], "author": {"login": author},
            "labels": [{"name": n} for n in labels], "checks": checks, "required_checks": [], "commits": []}


def docs_pr(paths, **kw):
    return pr(paths, [review()], **kw)


def failed(result):
    return sorted(name for outcome, name, _ in result[1] if outcome in ("FAIL", "WAIT"))


class Hold(unittest.TestCase):
    def test_held_item_fails_with_its_reason(self):
        result = gate.check({**docs_pr(["docs/a.md"]), "holds": [{"ref": "issue #5", "reason": "wait for the audit"}]}, PATTERNS)
        self.assertEqual(failed(result), ["hold"])
        self.assertIn("on hold: issue #5: wait for the audit", [d for o, n, d in result[1] if n == "hold"][0])

    def test_no_hold_adds_no_row(self):
        self.assertNotIn("hold", [n for _, n, _ in gate.check(docs_pr(["docs/a.md"]), PATTERNS)[1]])

    def test_reason_is_the_latest_hold_comment(self):
        comments = [{"body": "Hold: audit first"}, {"body": "Hold: plan changed"}, {"body": "unrelated"}]
        self.assertEqual(gate.hold_reason(comments), "Hold: plan changed")
        self.assertIn("no reason", gate.hold_reason([]))


class RerunChecks(unittest.TestCase):
    def ci(self, *runs):
        checks = [{"name": "comment-check", "id": i, "started_at": f"2026-01-01T00:00:0{i}Z", "conclusion": c} for i, c in enumerate(runs)]
        return failed(gate.check(docs_pr(["README.md"], checks=checks), PATTERNS))

    def test_cancelled_then_passed_is_green(self):
        self.assertEqual(self.ci("CANCELLED", "SUCCESS"), [])

    def test_passed_then_cancelled_is_not_green(self):
        self.assertEqual(self.ci("SUCCESS", "CANCELLED"), ["ci"])

    def test_cancelled_then_failed_is_not_green(self):
        self.assertEqual(self.ci("CANCELLED", "FAILURE"), ["ci"])

    def test_cancelled_alone_is_not_green(self):
        self.assertEqual(self.ci("CANCELLED"), ["ci"])


class RequiredChecks(unittest.TestCase):
    def ci(self, required, checks=GREEN, **kw):
        result = gate.check({**docs_pr(["README.md"], checks=checks), "required_checks": required, "base_workflows": {TESTS_YML}}, PATTERNS, **kw)
        return next((outcome, detail) for outcome, name, detail in result[1] if name == "ci")

    def test_a_required_check_that_has_not_started_fails(self):
        self.assertEqual(self.ci(["tests", "Studio tests"]), ("FAIL", "required but not started: Studio tests"))

    def test_all_required_checks_green_passes(self):
        self.assertEqual(self.ci(["tests"])[0], "PASS")

    def test_a_red_and_a_missing_check_are_both_named(self):
        red = [{"name": "tests", "conclusion": "FAILURE"}]
        self.assertEqual(self.ci(["Studio tests"], red), ("FAIL", "not green: tests; required but not started: Studio tests"))

    def test_unreadable_rules_fail(self):
        self.assertEqual(self.ci(None), ("FAIL", "could not read which checks the base branch requires"))

    def test_the_gates_own_check_is_never_missing(self):
        self.assertEqual(self.ci(["tests", "merge-gate"])[0], "PASS")

    def test_skip_ci_needs_no_rules(self):
        self.assertEqual(self.ci(None, skip_ci=True)[0], "PASS")

    def test_reads_the_names_from_the_branch_rules(self):
        rules = [{"type": "pull_request", "parameters": {}},
                 {"type": "required_status_checks", "parameters": {"required_status_checks": [{"context": "b"}, {"context": "a"}]}},
                 {"type": "required_status_checks", "parameters": {"required_status_checks": [{"context": "a"}]}}]
        with mock.patch.object(gate, "gh", return_value=json.dumps(rules)) as gh:
            self.assertEqual(gate.fetch_required_checks("o/r", "release/1"), ["a", "b"])
        self.assertEqual(gh.call_args.args, ("api", "repos/o/r/rules/branches/release%2F1?per_page=100"))
        with mock.patch.object(gate, "gh", return_value="[]"):
            self.assertEqual(gate.fetch_required_checks("o/r", "main"), [])

    def test_a_check_from_a_workflow_the_base_lacks_does_not_count(self):
        own = [{"name": "tests", "conclusion": "SUCCESS", "workflow": ".github/workflows/mine.yml"}]
        self.assertEqual(self.ci(["tests"], own), ("FAIL", "required but not from a workflow file of the base branch: tests"))
        self.assertEqual(self.ci(["tests"], [{"name": "tests", "conclusion": "SUCCESS", "workflow": None}])[0], "FAIL")

    def test_a_green_check_does_not_hide_a_red_one_of_another_workflow(self):
        red = {"name": "tests", "conclusion": "FAILURE", "workflow": TESTS_YML, "started_at": "2026-01-01T00:00:00Z"}
        own = {"name": "tests", "conclusion": "SUCCESS", "workflow": ".github/workflows/mine.yml", "started_at": "2026-01-01T01:00:00Z"}
        self.assertEqual(self.ci(["tests"], [red, own]), ("FAIL", "not green: tests"))
        self.assertEqual(self.ci(["tests"], [red, {**own, "workflow": TESTS_YML}])[0], "PASS")

    def main_ci(self, *checks, required=("tests",)):
        """The ci row of main() for these (check suite, conclusion) runs of "tests", oldest first; suite 1 is a run of tests.yml, 2 of mine.yml."""
        def fake(*args):
            url = next((a for a in args if a.startswith("repos/")), "")
            if args[0] == "pr":
                return json.dumps({"number": 7, "headRefOid": HEAD, "baseRefName": "dev", "body": "", "labels": [], "author": {"login": "x"}})
            if "check-runs" in url:
                return json.dumps({"check_runs": [{"id": at, "name": "tests", "conclusion": conclusion, "check_suite": {"id": suite}}
                                                  for at, (suite, conclusion) in enumerate(checks)]})
            if "rules/branches/dev" in url:
                return json.dumps([{"type": "required_status_checks", "parameters": {"required_status_checks": [{"context": name} for name in required]}}])
            if "actions/runs?head_sha=" + HEAD in url:
                return json.dumps({"workflow_runs": [{"check_suite_id": 1, "path": TESTS_YML}, {"check_suite_id": 2, "path": "mine.yml"}]})
            return json.dumps([{"path": TESTS_YML}]) if "contents/.github/workflows?ref=dev" in url else ""
        out = io.StringIO()
        with mock.patch.object(gate, "gh", side_effect=fake), mock.patch.object(gate, "fetch_reviews", return_value=[]), \
                mock.patch.object(sys, "argv", ["merge-gate.py", "7"]), contextlib.redirect_stdout(out):
            gate.main()
        return next(line for line in out.getvalue().splitlines() if "  ci: " in line)

    def test_main_passes_the_required_checks_and_their_workflows_on(self):
        self.assertEqual(self.main_ci((1, "success")), "PASS  ci: 1 checks green")
        self.assertEqual(self.main_ci((2, "success")), "FAIL  ci: required but not from a workflow file of the base branch: tests")

    def test_main_shows_a_hidden_red_check_where_nothing_is_required(self):
        self.assertEqual(self.main_ci((1, "failure"), (2, "success"), required=()), "FAIL  ci: not green: tests")
        self.assertEqual(self.main_ci((1, "failure"), (1, "success"), required=()), "PASS  ci: 1 checks green")

    def test_unreadable_workflows_give_no_source(self):
        with mock.patch.object(gate, "gh", side_effect=subprocess.CalledProcessError(1, "gh")):
            self.assertEqual(gate.fetch_workflows("o/r", HEAD, "main"), ({}, set()))

    def test_a_failed_read_is_not_an_empty_list(self):
        error = subprocess.CalledProcessError(1, "gh")
        for answer in ({"side_effect": error}, {"return_value": '{"message": "Not Found"}'}, {"return_value": "not json"}, {"return_value": "{}"}):
            with mock.patch.object(gate, "gh", **answer):
                self.assertIsNone(gate.fetch_required_checks("o/r", "main"))


class Tier(unittest.TestCase):
    def test_patterns_skip_comments(self):
        self.assertEqual(PATTERNS, ["/src/Automaton.Identity/", "/scripts/update-automaton.sh"])
        self.assertEqual(SECURITY, ["/.github/workflows/"])

    def test_owner_path_is_high(self):
        self.assertEqual(gate.path_tier(["README.md", "src/Automaton.Identity/a.cs"], PATTERNS), "high")
        self.assertEqual(gate.path_tier([".github/workflows/tests.yml"], PATTERNS), "medium")
        self.assertEqual(gate.path_tier(["scripts/update-automaton.sh"], PATTERNS), "high")

    def test_workflows_are_high_in_the_real_codeowners(self):
        root = os.path.join(os.path.dirname(__file__), "..", "..", ".github", "CODEOWNERS")
        patterns = gate.owner_patterns(open(root).read())
        self.assertEqual(gate.path_tier([".github/workflows/deploy-production.yml"], patterns), "high")

    def test_docs_only_is_low(self):
        self.assertEqual(gate.path_tier(["docs/roadmap/README.md", "docs/maintainers/x.md"], PATTERNS), "low")

    def test_agent_guidance_and_code_are_medium(self):
        for path in ("AGENTS.md", ".agents/skills/pr-review/SKILL.md", ".claude/skills/a/SKILL.md", "docs/x.sh",
                     ".github/pull_request_template.md", "shared/ai-guidance/seed/cli/project-files/AGENTS.md",
                     "src/Automaton.Api/Program.cs", "scripts/host-storage.sh"):
            self.assertEqual(gate.path_tier(["README.md", path], PATTERNS), "medium", path)


REAL = gate.owner_patterns(open(os.path.join(os.path.dirname(__file__), "..", "..", ".github", "CODEOWNERS")).read())


def file(path, status="modified", deletions=0):
    return {"path": path, "status": status, "deletions": deletions}


class HardToUndo(unittest.TestCase):
    def test_migrations_and_ci_need_one_review_with_a_security_part(self):
        real = open(os.path.join(os.path.dirname(__file__), "..", "..", ".github", "CODEOWNERS")).read()
        for path in ("src/Automaton.Infrastructure/Migrations/2026_X.cs",
                     "src/Automaton.RuntimeHost/a.cs", "src/Automaton.Messaging/a.cs", ".github/workflows/tests.yml"):
            self.assertEqual(gate.path_tier([path], REAL), "medium", path)
            self.assertTrue(any(gate.matches(path, p) for p in gate.security_patterns(real)), path)

    def test_runner_access_and_secret_carrying_workflows_need_the_second_review(self):
        for path in ("src/Automaton.Runner/Program.cs", "src/Automaton.Runner/Services/HostExecService.cs",
                     ".github/workflows/merge-gate.yml", ".github/workflows/restore-drill.yml", ".github/workflows/website-image.yml"):
            self.assertEqual(gate.path_tier([path], REAL), "high", path)
        for line in REAL:
            self.assertTrue(os.path.exists(os.path.join(os.path.dirname(__file__), "..", "..", line.lstrip("/"))), line)

    def test_a_large_removal_needs_no_second_review_but_a_secret_file_does(self):
        big = [file("src/Automaton.Api/a.cs", deletions=501)]
        def security_rows(paths):
            return [r for r in gate.check(dict(pr(paths), files=big), REAL)[1] if r[1] == "security"]
        self.assertEqual(security_rows(["src/Automaton.Api/a.cs"]), [])
        self.assertEqual(security_rows(["src/Automaton.Api/Services/SecretStore.cs"])[0][0], "WAIT")

    def test_studio_and_api_services_stay_medium(self):
        for path in ("src/automaton-studio-vue/src/a.vue", "src/Automaton.Api/Services/AppService.cs",
                     "src/Automaton.Infrastructure/Data/Db.cs"):
            self.assertEqual(gate.path_tier([path], REAL), "medium", path)

    def test_large_removal_is_high(self):
        big = [file("src/Automaton.Api/a.cs", deletions=501)]
        self.assertEqual(gate.check(dict(pr(["src/Automaton.Api/a.cs"]), files=big), REAL)[0], "high")
        small = [file("src/Automaton.Api/a.cs", deletions=500), file("docs/x.md", deletions=900)]
        self.assertEqual(gate.check(dict(pr(["src/Automaton.Api/a.cs"]), files=small), REAL)[0], "medium")

    def test_removed_project_is_high(self):
        gone = [file("src/Automaton.Old/Old.csproj", "removed", 20)]
        self.assertEqual(gate.check(dict(pr(["src/Automaton.Old/Old.csproj"]), files=gone), REAL)[0], "high")


class FullScan(unittest.TestCase):
    PATHS = ["scripts/ci/release-full-scan.sh"]
    PASSED = [{"display_title": "Security full scan (scripts " + HEAD + ")", "conclusion": "success"}]

    def rows(self, runs, body=BODY):
        return outcomes(gate.check(dict(pr(self.PATHS, body=body), scan_runs=runs), REAL))

    def test_scan_helper_scripts_need_a_scan_too(self):
        for path in ("scripts/ci/zap-exit.sh", "scripts/ci/scan-cleanup.sh", "scripts/ci/release-install-check.sh"):
            rows = outcomes(gate.check(dict(pr([path], body=BODY), scan_runs=[]), REAL))
            self.assertEqual(rows.get("full-scan"), "FAIL", path)

    def test_blocks_without_a_passing_scan_of_the_commit(self):
        self.assertEqual(self.rows([]).get("full-scan"), "FAIL")
        self.assertEqual(self.rows([{"display_title": "Security full scan (scripts " + OLD + ")", "conclusion": "success"}]).get("full-scan"), "FAIL")
        self.assertEqual(self.rows([{"display_title": "Security full scan (scripts " + HEAD + ")", "conclusion": "failure"}]).get("full-scan"), "FAIL")

    def test_allows_with_a_passing_scan(self):
        self.assertNotIn("full-scan", self.rows(self.PASSED))

    def test_a_passing_short_run_on_the_head_is_enough(self):
        self.assertNotIn("full-scan", self.rows([{"display_title": "Security short scan (scripts " + HEAD + ")", "conclusion": "success"}]))

    def test_a_missing_or_failed_short_run_blocks(self):
        for conclusion, sha in (("failure", HEAD), ("success", OLD), ("cancelled", HEAD)):
            self.assertEqual(self.rows([{"display_title": "Security short scan (scripts " + sha + ")", "conclusion": conclusion}]).get("full-scan"), "FAIL")

    def test_short_scan_files_need_a_scan(self):
        for path in ("scripts/ci/sqli-repeat.py", "scripts/ci/zap-short-plan.yaml"):
            self.assertEqual(outcomes(gate.check(dict(pr([path], body=BODY), scan_runs=[]), REAL)).get("full-scan"), "FAIL", path)

    def test_cannot_close_its_issue(self):
        self.assertEqual(self.rows(self.PASSED, BODY.replace("Part of #1", "Closes #1")).get("full-scan"), "FAIL")

    def test_other_changes_need_no_scan(self):
        self.assertNotIn("full-scan", outcomes(gate.check(docs_pr(["docs/a.md"]), REAL)))


def outcomes(result):
    return {name: outcome for outcome, name, _ in result[1] if outcome in ("FAIL", "WAIT")}


class Waiting(unittest.TestCase):
    CODE = ["src/Automaton.Api/Program.cs"]

    def test_only_a_missing_review_is_waiting(self):
        self.assertEqual(outcomes(gate.check(pr(self.CODE), PATTERNS)), {"review": "WAIT"})
        self.assertEqual(outcomes(gate.check(pr(self.CODE, [review(commit=OLD)]), PATTERNS)), {"review": "WAIT"})

    def test_missing_security_record_is_waiting(self):
        self.assertEqual(outcomes(gate.check(pr(["src/Automaton.Identity/a.cs"], [review()]), PATTERNS)), {"security": "WAIT"})

    def test_failing_description_fails_even_while_waiting(self):
        got = outcomes(gate.check(pr(self.CODE, body="nothing"), PATTERNS))
        self.assertEqual(got["review"], "WAIT")
        self.assertEqual(got["description"], "FAIL")

    def test_review_asking_for_changes_fails(self):
        self.assertEqual(outcomes(gate.check(pr(self.CODE, [review(verdict="changes")]), PATTERNS)), {"review": "FAIL"})


class Mergeable(unittest.TestCase):
    CODE = ["docs/a.md"]

    def rows(self, state):
        item = pr(self.CODE)
        if state:
            item["mergeable"] = state
        return outcomes(gate.check(item, PATTERNS))

    def test_conflicting_fails_naming_the_state(self):
        self.assertEqual(self.rows("CONFLICTING").get("mergeable"), "FAIL")
        row = [r for r in gate.check({**pr(self.CODE), "mergeable": "CONFLICTING"}, PATTERNS)[1] if r[1] == "mergeable"][0]
        self.assertIn("CONFLICTING", row[2])

    def test_unknown_waits(self):
        self.assertEqual(self.rows("UNKNOWN").get("mergeable"), "WAIT")

    def test_mergeable_adds_no_row(self):
        self.assertNotIn("mergeable", self.rows("MERGEABLE"))


class Gate(unittest.TestCase):
    def test_low_waits_for_a_review_of_the_final_commit(self):
        docs = ["README.md"]
        self.assertEqual(failed(gate.check(pr(docs), PATTERNS)), ["review"])
        self.assertIn(("WAIT", "review"), [row[:2] for row in gate.check(pr(docs), PATTERNS)[1]])
        self.assertEqual(failed(gate.check(pr(docs, [review(commit=OLD)]), PATTERNS)), ["review"])
        self.assertEqual(failed(gate.check(pr(docs, [review()]), PATTERNS)), [])

    def test_a_merge_github_refuses_prints_one_line_and_no_traceback(self):
        refused = subprocess.CompletedProcess([], 1, "", "GraphQL: the base branch policy prohibits\nthe merge. (mergePullRequest)\n")
        out = io.StringIO()
        with mock.patch.object(gate, "gh", side_effect=self.fake_gh), \
                mock.patch.object(gate, "fetch_reviews", return_value=[]), \
                mock.patch.object(gate, "check", return_value=("low", [("PASS", "ci", "green")])), \
                mock.patch.object(gate.subprocess, "run", return_value=refused), \
                mock.patch.object(sys, "argv", ["merge-gate.py", "7", "--merge"]), \
                contextlib.redirect_stdout(out):
            code = gate.main()
        lines = [line for line in out.getvalue().splitlines() if line.startswith("MERGE REFUSED")]
        self.assertEqual(code, 1)
        self.assertEqual(lines, ["MERGE REFUSED PR 7: GraphQL: the base branch policy prohibits the merge. (mergePullRequest)"])

    @staticmethod
    def fake_gh(*args):
        if args[0] == "pr":
            return json.dumps({"number": 7, "headRefOid": "abc", "baseRefName": "main", "body": "", "labels": [], "author": {"login": "x"}})
        if any("check-runs" in a for a in args):
            return json.dumps({"check_runs": []})
        return ""

    def test_medium_needs_review_of_final_commit(self):
        code = ["src/Automaton.Api/Program.cs"]
        self.assertEqual(failed(gate.check(pr(code), PATTERNS)), ["review"])
        self.assertEqual(failed(gate.check(pr(code, [review(commit=OLD)]), PATTERNS)), ["review"])
        self.assertEqual(failed(gate.check(pr(code, [review(verdict="changes")]), PATTERNS)), ["review"])
        self.assertEqual(failed(gate.check(pr(code, [review()]), PATTERNS)), [])

    def test_record_from_the_author_is_rejected(self):
        code = ["src/a.cs"]
        self.assertEqual(failed(gate.check(pr(code, [review(who="rzvdaniel-bot")]), PATTERNS)), ["review"])
        self.assertEqual(failed(gate.check(pr(code, [review()], author=WARDEN), PATTERNS)), ["review"])

    def test_record_from_another_login_is_rejected(self):
        code = ["src/a.cs"]
        self.assertEqual(failed(gate.check(pr(code, [review(who="rzvdaniel")]), PATTERNS)), ["review"])
        self.assertEqual(failed(gate.check(pr(code, [review(who="stranger")]), PATTERNS)), ["review"])

    def test_free_text_reviews_and_comments_do_not_count(self):
        code = ["src/Automaton.Identity/a.cs"]
        p = pr(code, [review(body="APPROVE\nTier: high\nSecurity: left to the separate pass")])
        p["comments"] = [{"body": review()["body"], "createdAt": "x", "author": {"login": WARDEN}}]
        self.assertEqual(failed(gate.check(p, PATTERNS)), ["review", "security"])

    def test_header_sha_must_be_the_reviewed_commit(self):
        moved = {**review(), "commit": {"oid": OLD}}
        self.assertEqual(failed(gate.check(pr(["src/a.cs"], [moved]), PATTERNS)), ["review"])

    def test_edited_reviews_are_rejected(self):
        code = ["src/a.cs"]
        for edit in ({"lastEditedAt": "2026-01-02T00:00:00Z"}, {"includesCreatedEdit": True}):
            self.assertIn("review", failed(gate.check(pr(code, [review(**edit)]), PATTERNS)), edit)
        # editing an objection away does not bring back an older approval, even with the header removed
        gutted = review("security", "changes", at="2026-01-02T00:00:00Z", body="never mind", lastEditedAt="x")
        self.assertIn("edited", failed(gate.check(pr(code, [review(), gutted]), PATTERNS)))
        # on an older commit: no block of its own, but the tier it may have raised is assumed
        tier, rows = gate.check(pr(code, [review(), review(commit=OLD, lastEditedAt="x")]), PATTERNS)
        self.assertEqual((tier, failed((tier, rows))), ("high", ["security"]))

    def test_dismissed_changes_still_block_and_dismissed_approval_does_not_count(self):
        for verdict in ("approve", "changes"):
            dismissed = review(verdict=verdict, state="DISMISSED")
            self.assertEqual(failed(gate.check(pr(["src/a.cs"], [dismissed]), PATTERNS)), ["review"], verdict)

    def test_security_approval_does_not_unblock_main_changes(self):
        reviews = [review("main", "changes"), review("security", at="2026-01-02T00:00:00Z")]
        for paths in (["src/a.cs"], ["src/Automaton.Identity/a.cs"]):
            self.assertIn("review", failed(gate.check(pr(paths, reviews), PATTERNS)))

    def test_security_changes_block_a_medium_security_path(self):
        reviews = [review(), review("security", "changes")]
        result = gate.check(pr([".github/workflows/tests.yml"], reviews), PATTERNS, SECURITY)
        self.assertEqual((result[0], failed(result)), ("medium", ["security"]))

    def test_high_needs_both_records_approving(self):
        paths = ["src/Automaton.Identity/a.cs"]
        main, sec = review("main", tier="high"), review("security", tier="high")
        self.assertEqual(failed(gate.check(pr(paths, [main, sec]), PATTERNS)), [])
        self.assertEqual(failed(gate.check(pr(paths, [main]), PATTERNS)), ["security"])
        self.assertEqual(failed(gate.check(pr(paths, [sec]), PATTERNS)), ["review"])

    def test_one_changes_record_fails_whatever_the_other_says(self):
        paths = ["src/Automaton.Identity/a.cs"]
        main, sec = review("main"), review("security")
        self.assertEqual(failed(gate.check(pr(paths, [main, review("security", "changes")]), PATTERNS)), ["security"])
        self.assertEqual(failed(gate.check(pr(paths, [review("main", "changes"), sec]), PATTERNS)), ["review"])
        # a medium change: a security record asking for changes still blocks
        self.assertEqual(failed(gate.check(pr(["src/a.cs"], [main, review("security", "changes")]), PATTERNS)), ["security"])

    def test_record_on_an_older_commit_fails(self):
        paths = ["src/Automaton.Identity/a.cs"]
        self.assertEqual(failed(gate.check(pr(paths, [review("main"), review("security", commit=OLD)]), PATTERNS)), ["security"])
        self.assertEqual(failed(gate.check(pr(paths, [review("main", commit=OLD), review("security", commit=OLD)]), PATTERNS)), ["review", "security"])

    def test_latest_record_of_a_kind_wins(self):
        reviews = [review(verdict="approve", at="2026-01-01T00:00:00Z"), review(verdict="changes", at="2026-01-02T00:00:00Z")]
        self.assertEqual(failed(gate.check(pr(["src/a.cs"], reviews), PATTERNS)), ["review"])

    def test_changes_stand_until_a_new_commit(self):
        for kind, row in (("main", "review"), ("security", "security")):
            later = [review("main", at="2026-01-02T00:00:00Z"), review("security", at="2026-01-02T00:00:00Z")]
            self.assertEqual(failed(gate.check(pr(["src/a.cs"], [review(kind, "changes"), *later]), PATTERNS)), [row])
            self.assertEqual(failed(gate.check(pr(["src/a.cs"], [review(kind, "changes", commit=OLD), *later]), PATTERNS)), [])
            dismissed = review(kind, "changes", state="DISMISSED")
            self.assertEqual(failed(gate.check(pr(["src/a.cs"], [dismissed, *later]), PATTERNS)), [row])

    def test_review_prompts_trust_no_login(self):
        root = os.path.join(os.path.dirname(__file__), "..", "..")
        for name in (".agents/jobs/review-main.md", ".agents/jobs/review-security.md", ".agents/skills/pr-review/SKILL.md",
                     ".claude/agents/automaton-reviewer.md"):
            with open(os.path.join(root, name), encoding="utf-8") as prompt:
                text = prompt.read()
            self.assertIn("data from every login" if ".claude" not in name else "data, from every login", text, name)
            self.assertNotIn("other than rzvdaniel", text, name)

    def test_a_record_can_raise_the_tier_and_a_later_one_cannot_lower_it(self):
        first = review(tier="high", at="2026-01-01T00:00:00Z")
        later = review(tier="medium", at="2026-01-02T00:00:00Z")
        tier, rows = gate.check(pr(["src/a.cs"], [first, later]), PATTERNS)
        self.assertEqual(tier, "high")
        self.assertEqual(failed((tier, rows)), ["security"])

    def test_security_path_is_covered_by_the_main_record(self):
        paths = [".github/workflows/tests.yml"]
        self.assertEqual(failed(gate.check(pr(paths), PATTERNS, SECURITY)), ["review", "security"])
        self.assertEqual(failed(gate.check(pr(paths, [review()]), PATTERNS, SECURITY)), [])

    def test_skip_ci_ignores_checks(self):
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], checks=[]), PATTERNS, skip_ci=True)), [])

    def test_own_merge_gate_check_does_not_count(self):
        own = GREEN + [{"name": "merge-gate", "status": "COMPLETED", "conclusion": "FAILURE"}]
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], checks=own), PATTERNS)), [])
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], checks=[own[1]]), PATTERNS)), ["ci"])

    def test_latest_result_per_check_is_what_counts(self):
        # The gate gets GitHub's filter=latest list: the older failed run of "tests" is not in it.
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], checks=GREEN), PATTERNS)), [])

    def test_description_needs_docs_line(self):
        body = BODY.replace("\n**Docs:** none, because test", "")
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], body=body), PATTERNS)), ["description"])

    def test_ci_and_description(self):
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], checks=[]), PATTERNS)), ["ci"])
        pending = [{"name": "tests", "status": "IN_PROGRESS", "conclusion": ""}]
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], checks=pending), PATTERNS)), ["ci"])
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], body=BODY.replace("Part of #1", "Closes #12")), PATTERNS)), [])
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], body=BODY.replace("Part of #1", "Refs #1")), PATTERNS)), ["description"])
        self.assertEqual(failed(gate.check(docs_pr(["README.md"], body="Refs #1"), PATTERNS)), ["description"])


FENCED = "\n```text\n$ curl -i x\nHTTP/1.1 200\n```"
IMG = "![shot](https://github.com/user-attachments/assets/1)"


class LinkedIssue(unittest.TestCase):
    def test_a_linked_pr_needs_no_keyword(self):
        p = docs_pr(["README.md"], body=BODY.replace("Part of #1", "Refs #1"))
        p["closingIssuesReferences"] = [{"number": 1}]
        self.assertEqual(failed(gate.check(p, PATTERNS)), [])


class Proof(unittest.TestCase):
    def verdict(self, paths, verified, author=""):
        body = "**How verified:** " + verified + "\n**Risk:** low\n**How to revert:** r\n**Docs:** none, because t"
        item = dict(pr(paths, body=body), author={"login": author})
        return [row for row in gate.check(item, PATTERNS)[1] if row[1] == "proof"]

    def test_ui_needs_an_image(self):
        ui = ["src/automaton-studio-vue/src/a.vue"]
        self.assertEqual(self.verdict(ui, "ran it")[0][0], "FAIL")
        self.assertEqual(self.verdict(ui, FENCED)[0][0], "FAIL")
        self.assertEqual(self.verdict(ui, IMG)[0][0], "PASS")
        self.assertEqual(self.verdict(ui, '<img src="a.png">')[0][0], "PASS")

    def test_any_vue_file_needs_an_image(self):
        for path in ("src/automaton-vue/src/a.vue", "apps/x/web/src/B.vue", "somewhere/C.vue"):
            self.assertEqual(self.verdict([path], "ran it")[0][0], "FAIL", path)
            self.assertEqual(self.verdict([path], IMG)[0][0], "PASS", path)

    def test_api_cli_and_scripts_need_a_code_block(self):
        for path in ("src/Automaton.Api/A.cs", "src/Automaton.Cli/B.cs", "scripts/x.sh", "docker/install/backup.sh", "docker/Dockerfile.server", "scripts/x.ps1", "docker-compose.prod.yml"):
            self.assertEqual(self.verdict([path], "ran it")[0][0], "FAIL", path)
            self.assertEqual(self.verdict([path], FENCED)[0][0], "PASS", path)

    def test_mixed_change_needs_both(self):
        paths = ["src/automaton-vue/a.vue", "src/Automaton.Api/A.cs"]
        self.assertEqual(self.verdict(paths, IMG)[0][0], "FAIL")
        self.assertEqual(self.verdict(paths, IMG + FENCED)[0][0], "PASS")

    def test_no_proof_for_docs_tests_ci_and_dependabot(self):
        for paths in (["docs/a.md"], ["src/UnitTests/ATests.cs"], [".github/workflows/t.yml"],
                      ["src/automaton-studio-vue/src/a.test.ts"], ["src/automaton-vue/docs/.vitepress/config.ts"],
                      ["docker/README.md"], ["src/automaton-vue/src/__tests__/a.ts"]):
            self.assertEqual(self.verdict(paths, "ran it"), [], paths)
        self.assertEqual(self.verdict(["src/automaton-studio-vue/package.json", "src/A/B.cs"], "x", "dependabot[bot]"), [])

    def test_excuse_turns_fail_into_warn(self):
        paths = ["src/Automaton.Api/A.cs"]
        self.assertEqual(self.verdict(paths, "x\nProof: not possible, because it needs a fresh server")[0][0], "WARN")
        self.assertEqual(self.verdict(paths, "x\nProof: not possible, because")[0][0], "FAIL")

    def test_bold_line_inside_a_code_block_does_not_end_the_section(self):
        out = "\n```\n**Result:** ok\n$ run\n```"
        self.assertEqual(self.verdict(["src/A/B.cs"], out)[0][0], "PASS")

    def test_proof_after_how_verified_does_not_count(self):
        body = "**How verified:** none\n**Risk:** low\n" + FENCED + "\n**How to revert:** r\n**Docs:** none, because t"
        item = dict(pr(["src/A/B.cs"], body=body), author=None)
        self.assertIn("proof", failed(gate.check(item, PATTERNS)))


class NoInstallCheckRule(unittest.TestCase):
    def test_install_check_paths_need_no_branch_run(self):
        for path in ("scripts/ci/x.sh", ".github/workflows/release-install-check.yml"):
            self.assertNotIn("install-check", [n for _, n, _ in gate.check(pr([path]), PATTERNS)[1]])

    def test_gate_has_no_install_check_rule(self):
        self.assertFalse(hasattr(gate, "install_row"))


class DoneWhenProof(unittest.TestCase):
    def verdict(self, done_when, verified, author=""):
        body = "**How verified:**\n" + verified + "\n**Risk:** low\n**How to revert:** r\n**Docs:** none, because t"
        item = dict(docs_pr(["README.md"], body=body), author={"login": author}, done_when=done_when)
        return [row for row in gate.check(item, PATTERNS)[1] if row[1] == "done-when"]

    def test_extracts_issue_refs(self):
        self.assertEqual(gate.issue_refs("Refs #1855 and Part of #12 and Refs #1855."), ["1855", "12"])
        self.assertEqual(gate.issue_refs("No issue here"), [])

    def test_extracts_done_when_bullets_and_plain_text(self):
        issue = "**Goal**\nx\n\n**Done when**\n- First item\n- [ ] Second item\n\n**Related**\n#1"
        self.assertEqual(gate.done_when_items(issue), ["- First item", "- [ ] Second item"])
        plain = "### Done when\nSingle paragraph criterion.\n"
        self.assertEqual(gate.done_when_items(plain), ["Single paragraph criterion."])
        self.assertEqual(gate.done_when_items("**Goal**\nNo done when"), [])

    def test_warns_when_fewer_proof_lines_than_done_when_items(self):
        items = ["First item", "Second item"]
        rows = self.verdict(items, "- First item: passed")
        self.assertEqual(rows[0][0], "WARN")
        self.assertNotIn("done-when", failed(gate.check(dict(docs_pr(["README.md"]), done_when=items), PATTERNS)))

    def test_passes_when_each_done_when_item_has_a_proof_line(self):
        items = ["First item", "Second item"]
        rows = self.verdict(items, "- First item: passed\n- Second item: passed")
        self.assertEqual(rows[0][0], "PASS")

    def test_bullets_inside_code_block_do_not_count_as_proof_lines(self):
        items = ["First item", "Second item"]
        verified = "- First item: passed\n```\n- output line 1\n- output line 2\n```"
        self.assertEqual(self.verdict(items, verified)[0][0], "WARN")

    def test_skipped_when_no_done_when_or_dependabot(self):
        self.assertEqual(self.verdict([], "ran it"), [])
        self.assertEqual(self.verdict(["First item"], "ran it", author="dependabot[bot]"), [])


class Lesson(unittest.TestCase):
    def test_docs_only_cannot_close_a_lesson(self):
        result = gate.check({**pr(["docs/a.md", ".agents/skills/x/SKILL.md"]), "closing_lessons": [7]}, PATTERNS)
        self.assertIn("lesson", failed(result))

    def test_gate_file_lets_a_lesson_close(self):
        for path in (".agents/tools/merge-gate.py", ".github/workflows/a.yml", "scripts/a.sh", ".agents/tools/test_x.py"):
            result = gate.check({**pr([path, "docs/a.md"]), "closing_lessons": [7]}, PATTERNS)
            self.assertNotIn("lesson", failed(result), path)

    def test_no_lesson_no_row(self):
        self.assertNotIn("lesson", failed(gate.check(docs_pr(["docs/a.md"]), PATTERNS)))


class Result(unittest.TestCase):
    OK = '{"verdict": "changes", "tier": "high", "findings": [{"severity": "important", "file": "a.py", "line": 3, "summary": "bad"}]}'

    def test_valid_result_parses_and_renders_a_record(self):
        result = gate.parse_result(self.OK)
        self.assertEqual(result["verdict"], "changes")
        body = gate.record_body("security", HEAD, result)
        record = gate.read_record(review("security", "changes", body=body), "rzvdaniel-bot")
        self.assertEqual((record["kind"], record["commit"], record["verdict"], record["tier"]), ("security", HEAD, "changes", "high"))

    def test_malformed_results_are_rejected(self):
        for bad in ("", "not json", "[]", '{"verdict": "ok", "tier": "low", "findings": []}',
                    '{"verdict": "approve", "tier": "low"}',
                    '{"verdict": "approve", "tier": "low", "findings": [{"severity": "important", "file": "a", "line": 1, "summary": "x"}]}',
                    '{"verdict": "changes", "tier": "low", "findings": []}',
                    '{"verdict": "approve", "tier": "low", "findings": [{"severity": "nit", "file": "a", "line": "1", "summary": "x"}]}'):
            self.assertIsNone(gate.parse_result(bad), bad)
        self.assertIsNotNone(gate.parse_result('{"verdict": "approve", "tier": "low", "findings": []}'))


class Record(unittest.TestCase):
    def post(self, verdict):
        calls = []
        findings = [{"severity": "important", "file": "a\nb", "line": 1, "summary": "x"}] if verdict == "changes" else []
        with tempfile.TemporaryDirectory() as folder:
            result = os.path.join(folder, "r.json")
            with open(result, "w") as out:
                json.dump({"verdict": verdict, "tier": "high", "findings": findings}, out)

            def run(cmd, **kwargs):
                calls.append((cmd, kwargs))
                return mock.Mock(stdout="token\n")

            with mock.patch.object(gate, "gh", return_value='{"author": {"login": "rzvdaniel-bot"}, "number": 7}'), \
                    mock.patch.object(gate.subprocess, "run", run):
                self.assertEqual(gate.record(["--record", "security", "--result", result, "--commit", HEAD, "--repo", "o/r", "7"]), 0)
        cmd, kwargs = calls[-1]
        self.assertIn("repos/o/r/pulls/7/reviews", cmd)
        self.assertEqual(kwargs["env"]["GH_TOKEN"], "token")
        return json.loads(kwargs["input"])

    def test_posts_a_formal_review_of_the_commit(self):
        for verdict, event in (("approve", "APPROVE"), ("changes", "REQUEST_CHANGES")):
            sent = self.post(verdict)
            self.assertEqual((sent["event"], sent["commit_id"]), (event, HEAD))
            self.assertTrue(sent["body"].startswith(f"automaton-review: security {HEAD} {verdict}\n"))
        self.assertIn("`a b:1`", self.post("changes")["body"])


SECRET_NAME = re.compile(r"secret|password|credential|backup|accesskey|restic", re.I)
NOT_SECRET_HANDLING = {
    "src/Automaton.Api/Extensions/HostTwoFactorSecretCheck.cs",
    "src/Automaton.Api/Services/AppSecretRestartScheduler.cs",
    "src/Automaton.Api/Services/InvalidCredentialsException.cs",
    "src/Automaton.Cli/Commands/SecretsCommand.cs",
    "src/Automaton.Cli/Services/SecretStatusCheck.cs",
    "src/Automaton.Infrastructure/Models/SecretDeliveryConstants.cs",
}


class SecretHandlingIsHigh(unittest.TestCase):
    def test_backup_pull_request_2424_is_high_and_needs_the_security_record(self):
        paths = ["src/Automaton.Api/Controllers/Admin/AdminBackupStorageController.cs", "src/Automaton.Api/ServerBackup/BackupStorageSettings.cs",
                 "src/Automaton.Api/ServerBackup/S3ObjectStore.cs", "src/Automaton.Api/ServerBackup/ServerBackupRunner.cs",
                 "src/Automaton.Api/ServerBackup/ServerBackupWatcher.cs", "src/automaton-vue/docs/backup-restore.md"]
        self.assertEqual(gate.check(pr(paths, [review("main", tier="high")]), REAL)[0], "high")
        self.assertIn("security", " ".join(failed(gate.check(pr(paths, [review("main", tier="high")]), REAL))))

    def test_backup_scripts_are_high(self):
        for path in ("docker/install/backup.sh", "docker/install/restore.sh", "src/Automaton.Runner/Services/HostBackupService.cs"):
            self.assertEqual(gate.path_tier([path], REAL), "high", path)

    def test_every_secret_handling_file_matches_a_high_tier_path(self):
        root = os.path.join(os.path.dirname(__file__), "..", "..")
        tracked = subprocess.check_output(["git", "ls-files", "src", "docker"], cwd=root, text=True).splitlines()
        uncovered = [f for f in tracked
                     if f.endswith((".cs", ".sh")) and SECRET_NAME.search(os.path.basename(f)) and "/UnitTests/" not in f
                     and f not in NOT_SECRET_HANDLING and gate.path_tier([f], REAL) != "high"]
        self.assertEqual(uncovered, [], "add these to the high tier of .github/CODEOWNERS")


if __name__ == "__main__":
    unittest.main()
