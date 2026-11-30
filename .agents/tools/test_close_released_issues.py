import importlib.util, os, unittest

spec = importlib.util.spec_from_file_location("cri", os.path.join(os.path.dirname(__file__), "close-released-issues.py"))
cri = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cri)

CTX = {"accept": set(), "reason": "", "published": set(), "website_sha": None}


def pr(kind, **in_release):
    return {"number": 1, "kind": kind, "in_release": in_release}


class Decide(unittest.TestCase):
    def test_server_in_release_closes(self):
        self.assertEqual(cri.decide(5, {"verified"}, [pr("server", server=True)], CTX)[0], "close")

    def test_unlabelled_issue_in_release_closes(self):
        self.assertEqual(cri.decide(5, set(), [pr("server", server=True)], CTX)[0], "close")
        self.assertEqual(cri.decide(5, set(), [pr("server", server=False)], CTX)[0], "skip")

    def test_verification_failed_is_not_closed(self):
        self.assertEqual(cri.decide(5, {"verification-failed"}, [pr("server", server=True)], CTX), ("skip", "verification-failed"))

    def test_server_not_in_release_kept(self):
        self.assertEqual(cri.decide(5, {"verified"}, [pr("server", server=False)], CTX)[0], "skip")

    def test_one_pr_missing_blocks(self):
        prs = [pr("server", server=True), pr("server", server=False)]
        self.assertEqual(cri.decide(5, {"verified"}, prs, CTX)[0], "skip")

    def test_no_pr_needs_human(self):
        self.assertEqual(cri.decide(5, {"verified"}, [], CTX)[0], "human")

    def test_website_needs_sha(self):
        self.assertEqual(cri.decide(5, {"verified"}, [pr("website")], CTX)[0], "human")
        ctx = dict(CTX, website_sha="abc")
        self.assertEqual(cri.decide(5, {"verified"}, [pr("website", website=True)], ctx)[0], "close")
        self.assertEqual(cri.decide(5, {"verified"}, [pr("website", website=False)], ctx)[0], "skip")

    def test_apps_need_published(self):
        self.assertEqual(cri.decide(5, {"verified"}, [pr("apps")], CTX)[0], "human")
        self.assertEqual(cri.decide(5, {"verified"}, [pr("apps")], dict(CTX, published={5}))[0], "close")

    def test_partial_and_failed_left_alone(self):
        self.assertEqual(cri.decide(5, {"verified-partial"}, [pr("server", server=True)], CTX)[0], "skip")
        self.assertEqual(cri.decide(5, {"verification-failed"}, [pr("server", server=True)], CTX)[0], "skip")

    def test_accept_needs_reason(self):
        ctx = dict(CTX, accept={5})
        self.assertEqual(cri.decide(5, {"verified-partial"}, [pr("server", server=True)], ctx)[0], "human")
        ctx["reason"] = "ok by owner"
        self.assertEqual(cri.decide(5, {"verified-partial"}, [pr("server", server=True)], ctx)[0], "close")

    def test_env_gap_closes_without_accept(self):
        self.assertEqual(cri.decide(5, {"verified-env-gap"}, [pr("server", server=True)], CTX)[0], "close")
        self.assertEqual(cri.decide(5, {"verified-env-gap"}, [pr("server", server=False)], CTX)[0], "skip")
        self.assertEqual(cri.decide(5, {"verified-env-gap", "verification-failed"}, [pr("server", server=True)], CTX)[0], "skip")


class Helpers(unittest.TestCase):
    def test_classify(self):
        self.assertEqual(cri.classify_files(["docs/a.md", "src/automaton-vue/x.vue"]), "website")
        self.assertEqual(cri.classify_files(["docs/a.md", "src/Server/x.cs"]), "server")
        self.assertEqual(cri.classify_files(["a"], repo_is_apps=True), "apps")
        self.assertIsNone(cri.classify_files([]))

    def test_compare_failure_needs_human(self):
        self.assertEqual(cri.decide(5, {"verified"}, [pr("server", server=None)], CTX)[0], "human")

    def test_failed_label_wins(self):
        self.assertEqual(cri.decide(5, {"verified", "verification-failed"}, [pr("server", server=True)], CTX)[0], "skip")

    def test_apps_refs_must_be_qualified(self):
        self.assertFalse(cri.references("Refs #12", 12, "o/main", True))
        self.assertTrue(cri.references("Refs o/main#12", 12, "o/main", True))

    def test_references(self):
        self.assertTrue(cri.references("Refs #12", 12))
        self.assertTrue(cri.references("part of rzvdaniel/automaton#12.", 12))
        self.assertFalse(cri.references("Refs #123", 12))
        self.assertFalse(cri.references("mentions #12", 12))

    def test_references_lists(self):
        self.assertTrue(cri.references("Refs #920, #921", 921))
        self.assertTrue(cri.references("Refs #920, #921", 920))
        self.assertTrue(cri.references("Part of #1, #2 and #3", 3))
        self.assertTrue(cri.references("Refs #1, #2, and #3", 3))
        self.assertTrue(cri.references("Part of #1 & #2", 2))
        self.assertFalse(cri.references("Refs o/main#1, #2", 2, "o/main", True))  # bare #N in another repo is that repo's
        self.assertFalse(cri.references("Refs #920, #921", 92))
        self.assertFalse(cri.references("Refs #920. Also #921", 921))
        self.assertTrue(cri.references("Refs o/main#1, o/main#2", 2, "o/main", True))


    def test_referenced_issues(self):
        self.assertEqual(cri.referenced_issues("Refs #12, #13 and #14"), [12, 13, 14])
        self.assertEqual(cri.referenced_issues("Closes rzvdaniel/automaton#1908"), [1908])
        self.assertEqual(cri.referenced_issues("Part of #1908"), [])
        self.assertTrue(cri.references("Closes #7", 7))
        self.assertEqual(cri.referenced_issues("mentions #12"), [])


if __name__ == "__main__":
    unittest.main()
