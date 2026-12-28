#!/usr/bin/env python3
"""A release that changes an infrastructure service is a pre-release until the owner publishes it (#2742)."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

REPO = Path(__file__).resolve().parents[2]
HOLD_BACK = REPO / 'scripts/ci/hold-back-notes.py'
PUBLISH = REPO / 'scripts/ci/publish-release.sh'


def run_hold_back(changes, body='Release report\n'):
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        notes = root / 'notes.md'
        notes.write_text(body)
        if changes is not None:
            (root / 'changes.md').write_text(changes)
        result = subprocess.run(['python3', str(HOLD_BACK), '--changes', str(root / 'changes.md'), '--notes', str(notes)],
                                capture_output=True, text=True, check=True)
        return result.stdout.strip(), notes.read_text()


class HoldBackTests(unittest.TestCase):
    def test_changed_service_makes_a_pre_release_whose_notes_name_the_restarts(self):
        kind, notes = run_hold_back('- traefik v3.6.2: Traefik restarts: a short outage of the public entry point.\n')
        self.assertEqual(kind, 'prerelease')
        self.assertIn('Pre-release', notes)
        self.assertIn('Traefik restarts', notes)
        self.assertIn('Release report', notes)

    def test_no_change_is_published_as_before(self):
        for changes in (None, '', '\n'):
            kind, notes = run_hold_back(changes)
            self.assertEqual((kind, notes), ('stable', 'Release report\n'))

    def test_workflow_publishes_with_the_mark_and_compares_against_the_newest_published_release(self):
        workflow = (REPO / '.github/workflows/server-release.yml').read_text()
        self.assertIn('hold_back=(--prerelease)', workflow)
        self.assertIn('"${hold_back[@]}"', workflow)
        previous = next(line for line in workflow.splitlines() if 'previous=$(gh release list' in line)
        self.assertIn('isPrerelease | not', previous)

    def test_publish_workflow_is_for_the_owner_only(self):
        workflow = (REPO / '.github/workflows/publish-release.yml').read_text()
        self.assertIn('workflow_dispatch', workflow)
        self.assertIn('github.actor == github.repository_owner', workflow)


class LatestLookupTests(unittest.TestCase):
    def test_cli_installers_use_the_latest_release_that_github_keeps_free_of_pre_releases(self):
        for name in ('install.sh', 'install.ps1'):
            text = (REPO / 'scripts/cli' / name).read_text()
            self.assertIn('releases/latest/download', text)
            self.assertIn('releases/download/', text)
            self.assertNotIn('/releases?', text)

    def test_installer_and_updater_skip_pre_releases(self):
        for name in ('install-automaton.sh', 'update-automaton.sh'):
            text = (REPO / 'scripts' / name).read_text()
            self.assertIn("not release['prerelease']", text)
            self.assertNotIn('tags/list', text)


class PublishTests(unittest.TestCase):
    def publish(self, version, state):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            log = root / 'gh.log'
            gh = root / 'gh'
            gh.write_text(f'''#!/bin/sh
echo "$*" >> {log}
case "$*" in
  "release view server-v0.2.1 --json isDraft,isPrerelease"*) echo "{state}" ;;
  "release view server-v0.2.1 --json body"*) printf '<!-- hold-back -->\\nnotice\\n<!-- /hold-back -->\\n\\nReport\\n' ;;
  "release view"*) exit 1 ;;
esac
''')
            gh.chmod(0o755)
            result = subprocess.run(['bash', str(PUBLISH), version], cwd=REPO, capture_output=True, text=True,
                                    env=os.environ | {'PATH': f'{root}:{os.environ["PATH"]}'})
            return result, log.read_text() if log.exists() else ''

    def test_refuses_a_version_that_does_not_exist(self):
        result, log = self.publish('0.9.9', 'false true')
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('does not exist', result.stderr)
        self.assertNotIn('release edit', log)

    def test_refuses_an_invalid_version(self):
        result, log = self.publish('latest', 'false true')
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(log, '')

    def test_removes_the_mark_and_the_notice(self):
        result, log = self.publish('0.2.1', 'false true')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('release edit server-v0.2.1 --prerelease=false --latest', log)

    def test_leaves_a_published_release_alone(self):
        result, log = self.publish('0.2.1', 'false false')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn('release edit', log)


if __name__ == '__main__':
    unittest.main()
