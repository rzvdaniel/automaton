#!/usr/bin/env python3
"""The release step takes the newest image in each line, skips young images and lists what restarts (#2156)."""
import datetime
import json
from pathlib import Path
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[1] / 'ci/resolve-infrastructure-images.py'
D = lambda c: 'sha256:' + c * 64
NOW = '2026-12-28T00:00:00+00:00'
OLD, YOUNG = '2026-12-01T00:00:00Z', '2026-12-26T00:00:00Z'
TAGS = {
    'postgres': [{'name': '16.4', 'digest': D('1'), 'last_updated': OLD}, {'name': '16.6', 'digest': D('2'), 'last_updated': OLD}, {'name': '17.1', 'digest': D('9'), 'last_updated': OLD}],
    'rabbitmq': [{'name': '4.0.1-management', 'digest': D('3'), 'last_updated': OLD}],
    'traefik': [{'name': 'v3.1.7', 'digest': D('4'), 'last_updated': OLD}, {'name': 'v3.2.0', 'digest': D('5'), 'last_updated': YOUNG}, {'name': 'v4.0.0', 'digest': D('8'), 'last_updated': OLD}],
    'python': [{'name': '3.13.1-alpine', 'digest': D('6'), 'last_updated': OLD}],
}


class ResolveTests(unittest.TestCase):
    def run_resolver(self, previous_lines=True, extra=()):
        directory = Path(tempfile.mkdtemp())
        (directory / 'lines').write_text('POSTGRES=16\nRABBITMQ=4\nTRAEFIK=3\nRESPONDER=3.13\n')
        (directory / 'previous.env').write_text(''.join(f'{k}_IMAGE={r}@{D("0")}\n' for k, r in (('POSTGRES', 'postgres'), ('RABBITMQ', 'rabbitmq'), ('TRAEFIK', 'traefik'), ('RESPONDER', 'python'))))
        if previous_lines:
            (directory / 'previous-lines').write_text((directory / 'lines').read_text())
        (directory / 'tags.json').write_text(json.dumps(TAGS))
        subprocess.run(['python3', str(SCRIPT), '--lines', str(directory / 'lines'), '--previous-env', str(directory / 'previous.env'),
                        '--previous-lines', str(directory / 'previous-lines'), '--env-out', str(directory / 'out.env'),
                        '--notes-out', str(directory / 'notes.md'), '--tags-fixture', str(directory / 'tags.json'), '--now', NOW, *extra], check=True)
        return dict(l.split('=', 1) for l in (directory / 'out.env').read_text().split()), (directory / 'notes.md').read_text()

    def test_takes_newest_in_each_line_skips_young_and_lists_restarts(self):
        env, notes = self.run_resolver()
        self.assertEqual(env['POSTGRES_IMAGE'], 'postgres@' + D('2'))
        self.assertEqual(env['TRAEFIK_IMAGE'], 'traefik@' + D('4'))
        self.assertIn('postgres 16.6: The database restarts.', notes)
        self.assertNotIn('v3.2.0', notes)

    def test_security_override_takes_a_young_image(self):
        env, notes = self.run_resolver(extra=('--allow-young', 'TRAEFIK'))
        self.assertEqual(env['TRAEFIK_IMAGE'], 'traefik@' + D('5'))
        self.assertIn('Traefik restarts', notes)

    def test_keeps_previous_images_when_the_previous_release_has_no_lines_file(self):
        env, notes = self.run_resolver(previous_lines=False)
        self.assertTrue(all(value.endswith(D('0')) for value in env.values()))
        self.assertEqual(notes, '')


if __name__ == '__main__':
    unittest.main()
