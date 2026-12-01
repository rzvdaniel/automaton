import importlib.util
import unittest
from pathlib import Path

TOOLS_DIR = Path(__file__).parent
spec = importlib.util.spec_from_file_location("icl", TOOLS_DIR / "install-check-label.py")
icl = importlib.util.module_from_spec(spec)
spec.loader.exec_module(icl)


class LabelTests(unittest.TestCase):
    def _make_runner(self, files):
        calls = []

        def run_cmd(cmd):
            calls.append(cmd)
            if cmd[:3] == ["gh", "pr", "view"]:
                return 0, "\n".join(files)
            return 0, ""

        return run_cmd, calls

    def test_updater_pr_gets_the_label(self):
        run_cmd, calls = self._make_runner(["scripts/update-automaton.sh", "src/Automaton.Api/A.cs"])
        msg = icl.label_pr("o/r", "42", run_cmd=run_cmd)
        self.assertIn("needs-install-check", msg)
        edits = [c for c in calls if c[:3] == ["gh", "pr", "edit"]]
        self.assertEqual(len(edits), 1)
        self.assertIn("--add-label", edits[0])

    def test_installer_compose_and_release_workflow_get_the_label(self):
        for path in ("scripts/install-automaton.sh", "docker/install/compose.yaml",
                     ".github/workflows/server-release.yml"):
            run_cmd, calls = self._make_runner([path])
            icl.label_pr("o/r", "42", run_cmd=run_cmd)
            self.assertEqual(len([c for c in calls if c[:3] == ["gh", "pr", "edit"]]), 1, path)

    def test_pr_touching_both_groups_still_gets_the_label(self):
        run_cmd, calls = self._make_runner(["scripts/ci/release-install-check.sh", "docker/install/restore.sh"])
        icl.label_pr("o/r", "42", run_cmd=run_cmd)
        self.assertEqual(len([c for c in calls if c[:3] == ["gh", "pr", "edit"]]), 1)

    def test_studio_and_install_check_prs_get_no_label(self):
        for files in (["src/automaton-studio-vue/src/a.vue"], ["scripts/ci/x.sh"],
                      [".github/workflows/release-install-check.yml"], ["scripts/uninstall-automaton.sh"]):
            run_cmd, calls = self._make_runner(files)
            msg = icl.label_pr("o/r", "42", run_cmd=run_cmd)
            self.assertIn("no label", msg, files)
            self.assertEqual([c for c in calls if c[:3] == ["gh", "pr", "edit"]], [], files)

    def test_unreadable_pr_raises(self):
        def failing(cmd):
            return 1, "not found" if cmd[:3] == ["gh", "pr", "view"] else (0, "")

        with self.assertRaises(RuntimeError):
            icl.label_pr("o/r", "42", run_cmd=failing)


if __name__ == "__main__":
    unittest.main()
