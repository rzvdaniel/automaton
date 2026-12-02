#!/usr/bin/env python3
"""Run the updater's guard steps against the real previous release (#2020).

The installed release is the latest published server bundle (AUTOMATON_PREVIOUS_BUNDLE, an automaton-server.tar.gz
downloaded by the workflow); the target is built from this checkout the way server-release.yml builds it: this
checkout's compose.yaml and update.sh, and a release.env with the keys the release writes (infrastructure pins
carried over from the previous release, placeholder digests for the images the release builds). Compose is rendered
by the real `docker compose config`; everything else docker does is faked as in server-updater-test.py. The updater
must get past the manifest, image, service and volume checks; any refusal fails the pull request.
"""
import hashlib
import importlib.util
import os
from pathlib import Path
import re
import shutil
import tarfile
import unittest

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('server_updater_test', HERE / 'server-updater-test.py')
base = importlib.util.module_from_spec(spec)
spec.loader.exec_module(base)

REAL_DOCKER = shutil.which('docker')
# What server-release.yml writes into release.env besides the pinned infrastructure images.
BUILT_BY_RELEASE = ('API', 'WORKER', 'STUDIO', 'AGE', 'RUNNER')
CARRIED_OVER = ('RABBITMQ', 'TRAEFIK', 'POSTGRES', 'RESPONDER')
ARCHIVE = os.environ.get('AUTOMATON_PREVIOUS_BUNDLE', '')


@unittest.skipUnless(ARCHIVE, 'Set AUTOMATON_PREVIOUS_BUNDLE to the latest published automaton-server.tar.gz.')
class UpdaterAgainstPreviousRelease(base.ServerUpdaterTests):
    def setUp(self):
        super().setUp()
        previous = self.root / 'previous'
        previous.mkdir()
        with tarfile.open(ARCHIVE, 'r:gz') as tar:
            members = [m for m in tar.getmembers() if m.name in ('automaton-server/release.env', 'automaton-server/compose.yaml', 'automaton-server/version')]
            tar.extractall(previous, members=members, filter='data')
        bundle = previous / 'automaton-server'
        self.previous_version = (bundle / 'version').read_text().strip()
        shutil.copy2(bundle / 'release.env', self.install / 'release.env')
        shutil.copy2(bundle / 'compose.yaml', self.install / 'compose.yaml')
        (self.install / 'version').write_text(self.previous_version + '\n')
        old = dict(line.split('=', 1) for line in (bundle / 'release.env').read_text().splitlines() if '=' in line)
        target = {name + '_IMAGE': old[name + '_IMAGE'] for name in CARRIED_OVER if name + '_IMAGE' in old}
        for index, name in enumerate(BUILT_BY_RELEASE):
            target[name + '_IMAGE'] = f'example.invalid/{name.lower()}@sha256:{index + 1:x}' + '0' * 63
        self.target_manifest = ''.join(f'{key}={value}\n' for key, value in target.items())
        # Real `compose config`, faked everything else.
        fake = self.bin / 'docker'
        fake.rename(self.bin / 'docker-fake')
        fake.write_text(f'''#!/bin/sh
case "$*" in
  *"compose "*" config "*) exec {REAL_DOCKER} "$@" ;;
esac
exec "{self.bin}/docker-fake" "$@"
''')
        fake.chmod(0o755)

    def test_updater_guards_accept_this_checkout_over_the_latest_release(self):
        archive, checksum = self.bundle(target=self.target_manifest, compose_file=(base.REPO / 'docker/install/compose.yaml').read_text())
        major, minor, patch = (int(part) for part in re.fullmatch(r'server-v(\d+)\.(\d+)\.(\d+)', self.previous_version).groups())
        (self.root / 'bundle-source/automaton-server/version').write_text(f'server-v{major}.{minor}.{patch + 1}\n')
        archive.unlink()
        with tarfile.open(archive, 'w:gz') as tar:
            tar.add(self.root / 'bundle-source/automaton-server', arcname='automaton-server')
        checksum.write_text(f'{hashlib.sha256(archive.read_bytes()).hexdigest()}  automaton-server.tar.gz\n')
        result = base.subprocess.run(['bash', str(base.REPO / 'scripts/update-automaton.sh'), '--version', f'server-v{major}.{minor}.{patch + 1}',
                                      '--install-dir', str(self.install), '--config-dir', str(self.config),
                                      '--bundle', str(archive), '--checksum', str(checksum)],
                                     env=self.environment, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, 'The updater refuses this checkout as an upgrade from ' + self.previous_version + ':\n' + result.stdout + result.stderr)


def load_tests(loader, tests, pattern):
    return unittest.TestSuite([UpdaterAgainstPreviousRelease('test_updater_guards_accept_this_checkout_over_the_latest_release')])


if __name__ == '__main__':
    unittest.main()
