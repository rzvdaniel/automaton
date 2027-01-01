import importlib.util, os, tempfile, unittest

spec = importlib.util.spec_from_file_location("review_pr", os.path.join(os.path.dirname(__file__), "review-pr.py"))
tool = importlib.util.module_from_spec(spec)
spec.loader.exec_module(tool)
A, B, C = "a" * 40, "b" * 40, "c" * 40


def record(kind, commit, at, who="rzvdaniel-warden", verdict="changes"):
    return {"body": f"automaton-review: {kind} {commit} {verdict}\nTier: medium\n- finding on {commit[0]}\n", "submittedAt": at,
            "author": {"login": who}, "state": "CHANGES_REQUESTED", "commit": {"oid": commit}, "lastEditedAt": None, "includesCreatedEdit": False}


class Previous(unittest.TestCase):
    def test_latest_earlier_record_of_the_kind(self):
        reviews = [record("main", B, "2026-01-02"), record("main", A, "2026-01-01"), record("security", A, "2026-01-03"), record("main", C, "2026-01-04")]
        commit, text = tool.previous(reviews, "rzvdaniel-bot", "main", C)
        self.assertEqual(commit, B)
        self.assertIn("finding on b", text)

    def test_other_logins_never_count(self):
        self.assertIsNone(tool.previous([record("main", A, "2026-01-01", who="rzvdaniel-bot")], "x", "main", C))
        self.assertIsNone(tool.previous([], "x", "main", C))


class Check(unittest.TestCase):
    def test_missing_malformed_and_valid_results(self):
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "r.json")
            self.assertEqual(tool.main(["check", path]), 1)
            for text, code in (("no json", 1), ('{"verdict": "approve", "tier": "low", "findings": []}', 0)):
                with open(path, "w") as out:
                    out.write(text)
                self.assertEqual(tool.main(["check", path]), code, text)


if __name__ == "__main__":
    unittest.main()
