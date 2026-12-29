import importlib.util, subprocess, sys, unittest
from pathlib import Path

TOOL = Path(__file__).with_name("test-server-cleanup.py")


def load():
    spec = importlib.util.spec_from_file_location("cleanup", TOOL)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class FakeApi:
    def __init__(self):
        self.deleted = []

    def call(self, method, path, body=None):
        if method == "DELETE":
            self.deleted.append(path)
            return 204, None
        if path == "/api/apps":
            return 200, [{"id": "a", "name": "e2e-12-mine"}, {"id": "b", "name": "e2e-123-other"}, {"id": "c", "name": "shop"}]
        return 200, []


class Cleanup(unittest.TestCase):
    def test_issue_removes_only_its_own_items(self):
        tool, api = load(), FakeApi()
        tool.limit_to_issue(12)
        self.assertEqual(tool.clean(api, "USER", None, True), 0)
        self.assertEqual(api.deleted, ["/api/apps/a"])

    def test_without_issue_every_e2e_item_goes(self):
        tool, api = load(), FakeApi()
        tool.clean(api, "USER", None, True)
        self.assertEqual(api.deleted, ["/api/apps/a", "/api/apps/b"])

    def test_apply_needs_a_scope(self):
        run = subprocess.run([sys.executable, str(TOOL), "--apply"], capture_output=True, text=True)
        self.assertEqual(run.returncode, 2)
        self.assertIn("--issue", run.stderr)


if __name__ == "__main__":
    unittest.main()
