#!/usr/bin/env python3
"""fail2ban filters match scanner and failed sign-in lines of Traefik's JSON access log and never real traffic;
the installer script writes the jails and logrotate files and carries the owner's ignoreip into the Automaton jails."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

REPO = Path(__file__).resolve().parents[2]
SOURCE = REPO / 'docker/install/fail2ban'


def line(host, status, request_host, method, path, auth_failure=None, router='api@file'):
    fields = {'ClientAddr': f'{host}:5', 'ClientHost': host, 'DownstreamStatus': status, 'RequestHost': request_host,
              'RequestMethod': method, 'RequestPath': path, 'RouterName': router, 'time': '2026-11-18T10:46:00Z'}
    if auth_failure:
        fields['downstream_X-Automaton-Auth-Failure'] = auth_failure
    return json.dumps(dict(sorted(fields.items())), separators=(',', ':'))


@unittest.skipUnless(shutil.which('fail2ban-regex'), 'fail2ban-regex is not installed')
class FilterTests(unittest.TestCase):
    def matches(self, filter_name, lines):
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / 'access.log'
            log.write_text('\n'.join(lines) + '\n')
            out = subprocess.run(['fail2ban-regex', str(log), str(SOURCE / 'filter.d' / f'{filter_name}.conf')],
                                 capture_output=True, text=True).stdout
        return int(out.split('Lines:')[1].split('matched')[0].split(',')[-1])

    def test_scanner_filter_matches_only_junk_404s(self):
        junk = [('studio.x.com', '/.env'), ('a.apps.x.com', '/wp-admin/setup.php'), ('a.apps.x.com', '/x/credentials.json'),
                ('a.apps.x.com', '/index.php?a=1'), ('studio.x.com', '/anything-unknown'), ('api.x.com', '/.git/config')]
        self.assertEqual(self.matches('automaton-scanner', [line('9.9.9.9', 404, h, 'GET', p) for h, p in junk]), len(junk))
        real = [(404, 'a.apps.x.com', 'GET', '/deep/link'), (200, 'a.apps.x.com', 'GET', '/deep/link/credentials'),
                (200, 'studio.x.com', 'GET', '/.env'), (404, 'studio.x.com', 'GET', '/.well-known/acme-challenge/t'),
                (404, 'studio.x.com', 'GET', '/api/apps/1'), (404, 'studio.x.com', 'GET', '/assets/old-chunk.js'),
                (101, 'api.x.com', 'GET', '/hubs/studio'), (200, 'a.apps.x.com', 'POST', '/upload'),
                (200, 'api.x.com', 'POST', '/api/apps/1/files')]
        self.assertEqual(self.matches('automaton-scanner', [line('8.8.8.8', s, h, m, p) for s, h, m, p in real]), 0)

    def test_signin_filter_matches_only_failed_sign_ins(self):
        failed = line('7.7.7.7', 401, 'studio.x.com', 'POST', '/api/Account/LoginUser')
        ok = [line('7.7.7.7', 200, 'studio.x.com', 'POST', '/api/Account/LoginUser'),
              line('7.7.7.7', 401, 'studio.x.com', 'GET', '/api/apps'), line('7.7.7.7', 401, 'a.apps.x.com', 'POST', '/login')]
        self.assertEqual(self.matches('automaton-signin', [failed, failed] + ok), 2)

    def test_signin_filter_matches_rejected_api_keys_only(self):
        bad = [line('6.6.6.6', 401, 'api.x.com', 'GET', '/api/apps', 'api-key'), line('6.6.6.6', 429, 'api.x.com', 'GET', '/api/apps', 'api-key')]
        ok = [line('6.6.6.6', 401, 'api.x.com', 'GET', '/api/apps'), line('6.6.6.6', 429, 'api.x.com', 'GET', '/api/apps'),
              line('6.6.6.6', 200, 'api.x.com', 'GET', '/api/apps')]
        self.assertEqual(self.matches('automaton-signin', bad + ok), 2)

    def test_signin_filter_never_counts_the_answer_of_an_app(self):
        app = 'private-0f3c-runtime@file'
        answers = [line('5.5.5.5', 401, 'a.apps.x.com', 'POST', '/api/Account/LoginUser', router=app),
                   line('5.5.5.5', 401, 'a.apps.x.com', 'GET', '/', 'api-key', router=app)]
        self.assertEqual(self.matches('automaton-signin', answers), 0)
        hidden = line('5.5.5.5', 401, 'api.x.com', 'POST', '/api/Account/LoginUser?"RouterName":"x-runtime@file"')
        self.assertEqual(self.matches('automaton-signin', [hidden]), 1)


class InstallScriptTests(unittest.TestCase):
    def test_web_jail_thresholds_leave_headroom_for_shared_addresses(self):
        text = (SOURCE / 'jail.conf.in').read_text()

        def section(name):
            lines, inside = [], False
            for line in text.splitlines():
                if line.startswith('['):
                    inside = line == f'[{name}]'
                elif inside:
                    lines.append(line)
            return '\n'.join(lines)

        for name, retry, find, ban in (('automaton-scanner', '20', '60', '1h'),
                                       ('automaton-signin', '10', '600', '1h')):
            part = section(name)
            self.assertIn(f'maxretry = {retry}', part, name)
            self.assertIn(f'findtime = {find}', part, name)
            self.assertIn(f'bantime = {ban}', part, name)

    def test_writes_jails_and_logrotate_and_keeps_owner_ignoreip(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp = Path(tmp)
            install, etc, rotate, bin_dir = tmp / 'install', tmp / 'etc', tmp / 'rotate', tmp / 'bin'
            shutil.copytree(SOURCE, install / 'fail2ban')
            bin_dir.mkdir()
            volume = tmp / 'volume'
            volume.mkdir()
            (bin_dir / 'fail2ban-client').write_text('#!/bin/sh\n')
            # Traefik runs with a renamed certificates volume: only its container mount reveals it; no compose-labelled volume exists.
            (bin_dir / 'docker').write_text(f'#!/bin/sh\ncase "$1" in compose) case "$*" in *"ps -q traefik"*) echo abc123;; esac;; ps) echo evil-app-traefik;; inspect) [ "$2" = -f ] && [ "$4" = abc123 ] && echo {volume};; *) exit 0;; esac\n')
            for stub in bin_dir.iterdir():
                stub.chmod(0o755)
            env = {k: v for k, v in os.environ.items() if k != 'SSH_CONNECTION'} | {'PATH': f'{bin_dir}:{os.environ["PATH"]}', 'AUTOMATON_FAIL2BAN_ETC': str(etc),
                                'AUTOMATON_LOGROTATE_DIR': str(rotate)}
            run = lambda: subprocess.run(['bash', str(REPO / 'docker/install/fail2ban.sh'), '--install-dir', str(install)],
                                         env=env, capture_output=True, text=True)
            result = run()
            self.assertEqual(result.returncode, 0, result.stderr)
            jail = (etc / 'jail.d/automaton.conf').read_text()
            self.assertIn(f'logpath = {volume}/logs/access.log', jail)
            self.assertNotIn('@TRAEFIK_LOG@', jail)
            self.assertEqual(jail.count('banaction = iptables-multiport\nchain = DOCKER-USER\n'), 2)
            self.assertNotIn('[chain=', jail)
            self.assertIn('[sshd]\nenabled = true\nignoreip = %(known/ignoreip)s 127.0.0.1/8 ::1 \n', jail)
            self.assertTrue((etc / 'filter.d/automaton-scanner.conf').is_file())
            self.assertIn('copytruncate', (rotate / 'automaton-traefik').read_text())
            self.assertTrue((volume / 'logs/access.log').is_file())
            self.assertEqual(jail.count('\n[DEFAULT]\n'), 1)
            self.assertEqual(jail.count('bantime.increment = true'), 2)
            self.assertEqual(jail.count('ignoreip = %(known/ignoreip)s 127.0.0.1/8 ::1\n'), 2)
            # The owner's jail.local is never copied into the jails: they extend it live.
            (etc / 'jail.local').write_text('[DEFAULT]\nignoreip = 203.0.113.7\n')
            self.assertEqual(run().returncode, 0)
            self.assertNotIn('203.0.113.7', (etc / 'jail.d/automaton.conf').read_text())
            # Only real addresses count: ":0" from "who -m" is dropped.
            env['SSH_CONNECTION'] = ':0 1 2 3'
            self.assertEqual(run().returncode, 0)
            self.assertNotIn(':0', (etc / 'jail.d/automaton.conf').read_text().split('[sshd]')[1].split('[automaton')[0].split('::1')[1])
            # The administrator's SSH address is allowlisted for sshd and kept by later runs from elsewhere.
            env['SSH_CONNECTION'] = '198.51.100.9 50000 192.0.2.1 22'
            self.assertEqual(run().returncode, 0)
            env['SSH_CONNECTION'] = '198.51.100.10 50000 192.0.2.1 22'
            self.assertEqual(run().returncode, 0)
            jail = (etc / 'jail.d/automaton.conf').read_text()
            self.assertIn('[sshd]\nenabled = true\nignoreip = %(known/ignoreip)s 127.0.0.1/8 ::1 198.51.100.9 198.51.100.10\n', jail)
            # An IPv6 scope suffix is stripped: "%" would break fail2ban's config parsing.
            env['SSH_CONNECTION'] = 'fe80::1%eth0 50000 fe80::2 22'
            self.assertEqual(run().returncode, 0)
            jail = (etc / 'jail.d/automaton.conf').read_text()
            self.assertNotIn('%eth0', jail)
            self.assertIn('198.51.100.10 fe80::1\n', jail)
            self.assertIn('203.0.113.7', (etc / 'jail.local').read_text())
            # No running Traefik and no labelled volume: the script fails loudly instead of skipping the web jails.
            (bin_dir / 'docker').write_text('#!/bin/sh\nexit 0\n')
            failed = run()
            self.assertNotEqual(failed.returncode, 0)
            self.assertIn('web jails automaton-scanner and automaton-signin were not set up', failed.stderr)

if __name__ == '__main__':
    unittest.main()
