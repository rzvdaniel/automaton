#!/usr/bin/env python3
"""The release step takes the newest image in each line, skips young images, groups data service patches and lists what restarts (#2156, #2822)."""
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
    def run_resolver(self, previous_lines=True, extra=(), patched='2026-11-28T00:00:00+00:00', tags=TAGS):
        directory = self.directory = Path(tempfile.mkdtemp())
        if patched:
            (directory / 'previous-patch').write_text(patched + '\n')
        (directory / 'lines').write_text('POSTGRES=16\nRABBITMQ=4\nTRAEFIK=3\nRESPONDER=3.13\n')
        (directory / 'previous.env').write_text(''.join(f'{k}_IMAGE={r}@{D("0")}\n' for k, r in (('POSTGRES', 'postgres'), ('RABBITMQ', 'rabbitmq'), ('TRAEFIK', 'traefik'), ('RESPONDER', 'python'))))
        if previous_lines:
            (directory / 'previous-lines').write_text((directory / 'lines').read_text())
        (directory / 'tags.json').write_text(json.dumps(tags))
        subprocess.run(['python3', str(SCRIPT), '--lines', str(directory / 'lines'), '--previous-env', str(directory / 'previous.env'),
                        '--previous-lines', str(directory / 'previous-lines'), '--env-out', str(directory / 'out.env'),
                        '--previous-data-patch', str(directory / 'previous-patch'), '--data-patch-out', str(directory / 'patch'), '--waiting-out', str(directory / 'waiting'),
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

    def data_images(self, **arguments):
        env, notes = self.run_resolver(**arguments)
        read = lambda name: (self.directory / name).read_text()
        return env['POSTGRES_IMAGE'][-1], env['RABBITMQ_IMAGE'][-1], notes, read('waiting'), read('patch').strip()

    def test_data_services_wait_for_the_period_and_are_then_taken_together(self):
        postgres, rabbitmq, notes, waiting, patched = self.data_images(patched='2026-11-29T00:00:00+00:00')
        self.assertEqual((postgres, rabbitmq, patched), ('0', '0', '2026-11-29T00:00:00+00:00'))
        self.assertNotIn('postgres', notes)
        self.assertIn('traefik', notes)
        self.assertIn('postgres 16.6 (published 2026-12-01) waits for a release from 2026-12-29', waiting)
        self.assertIn('rabbitmq 4.0.1-management', waiting)
        self.assertIn('remove it once the release with the fix is no longer a pre-release', waiting)
        postgres, rabbitmq, notes, waiting, patched = self.data_images()
        self.assertEqual((postgres, rabbitmq, waiting, patched), ('2', '3', '', NOW))
        self.assertIn('RabbitMQ restarts', notes)

    def test_a_security_fix_of_a_data_service_does_not_wait_and_brings_the_other_one(self):
        postgres, rabbitmq, _, waiting, patched = self.data_images(patched=NOW, extra=('--allow-young', 'TRAEFIK, POSTGRES'))
        self.assertEqual((postgres, rabbitmq, waiting, patched), ('2', '3', '', NOW))

    def test_an_override_without_a_newer_image_does_not_end_the_wait(self):
        tags = TAGS | {'postgres': [{'name': '16.4', 'digest': D('0'), 'last_updated': OLD}]}
        postgres, rabbitmq, _, waiting, _ = self.data_images(patched=NOW, extra=('--allow-young', 'POSTGRES'), tags=tags)
        self.assertEqual((postgres, rabbitmq), ('0', '0'))
        self.assertIn('rabbitmq', waiting)

    def test_the_period_starts_now_without_a_date_and_goes_on_without_a_newer_image(self):
        self.assertEqual(self.data_images(patched=None)[4], NOW)
        same = TAGS | {name: [dict(tag, digest=D('0')) for tag in TAGS[name]] for name in ('postgres', 'rabbitmq')}
        self.assertEqual(self.data_images(tags=same)[3:], ('', '2026-11-28T00:00:00+00:00'))

    def test_keeps_previous_images_when_the_previous_release_has_no_lines_file(self):
        env, notes = self.run_resolver(previous_lines=False)
        self.assertTrue(all(value.endswith(D('0')) for value in env.values()))
        self.assertEqual(notes, '')


if __name__ == '__main__':
    unittest.main()
