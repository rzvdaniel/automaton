import importlib.util, unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("nc", Path(__file__).with_name("new-comments.py"))
nc = importlib.util.module_from_spec(spec); spec.loader.exec_module(nc)


def diff(path, lines):
    body = "".join(f"+{l}\n" for l in lines)
    return f"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -0,0 +1,{len(lines)} @@\n{body}"


Q = chr(34) * 3
FOUR = diff("src/A.cs", ["/// <summary>x</summary>", "// a", "// b", "// c", "var x = 1;"])


class Check(unittest.TestCase):
    def test_four_lines_without_reason_fail(self):
        self.assertEqual(nc.check(FOUR, "")[0], 1)

    def test_four_lines_with_reason_pass(self):
        self.assertEqual(nc.check(FOUR, "Summary\nComments: workaround for #1\n")[0], 0)

    def test_three_lines_pass(self):
        d = diff("src/A.cs", ["// a", "// b", "// c", "var x = 1;"])
        self.assertEqual(nc.check(d, "")[0], 0)

    def test_empty_reason_does_not_count(self):
        self.assertEqual(nc.check(FOUR, "Comments:\n")[0], 1)


class Kinds(unittest.TestCase):
    def test_shebang_and_generated_excluded(self):
        self.assertEqual(nc.count(diff("a.sh", ["#!/usr/bin/env bash", "echo hi"])), 0)
        self.assertEqual(nc.count(diff("src/Migrations/1.cs", ["// a"] * 9)), 0)
        self.assertEqual(nc.count(diff("src/X.g.cs", ["// a"] * 9)), 0)

    def test_python_docstring_and_hash(self):
        d = diff("a.py", ['def f():', '    ' + Q + 'one', '    two' + Q, '    # note', '    return 1'])
        self.assertEqual(nc.count(d), 3)

    def test_vue_ts_and_other_files(self):
        self.assertEqual(nc.count(diff("a.vue", ["<!-- x -->", "  // y", "const a = 1"])), 2)
        self.assertEqual(nc.count(diff("a.md", ["# Title"])), 0)

    def test_removed_lines_ignored(self):
        d = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1,4 +1,0 @@\n-// a\n-// b\n-// c\n-// d\n"
        self.assertEqual(nc.count(d), 0)


class LiveBody(unittest.TestCase):
    def fake(self, code, out="", err=""):
        return lambda *a, **k: type("R", (), {"returncode": code, "stdout": out, "stderr": err})()

    def test_reads_current_description_not_event(self):
        body = nc.live_body(7, self.fake(0, "Comments: fixed\n"))
        self.assertEqual(nc.check(FOUR, body)[0], 0)

    def test_failed_lookup_raises(self):
        with self.assertRaises(RuntimeError):
            nc.live_body(7, self.fake(1, err="boom"))

    def test_main_fails_when_lookup_fails(self):
        import os
        old = os.environ.get("PR_NUMBER")
        os.environ["PR_NUMBER"] = "7"
        orig = nc.live_body
        nc.live_body = lambda pr: (_ for _ in ()).throw(RuntimeError("no"))
        try:
            self.assertEqual(nc.main(), 1)
        finally:
            nc.live_body = orig
            os.environ.pop("PR_NUMBER") if old is None else os.environ.__setitem__("PR_NUMBER", old)


class Workflow(unittest.TestCase):
    def test_workflow_does_not_read_event_body(self):
        text = Path(__file__).parents[2].joinpath(".github/workflows/comment-check.yml").read_text()
        self.assertNotIn("pull_request.body", text)
        self.assertIn("PR_NUMBER", text)


if __name__ == "__main__":
    unittest.main()
