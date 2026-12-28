#!/usr/bin/env python3
"""Pick the newest patch of each infrastructure image inside its allowed line (#2156).

Writes the *_IMAGE lines for release.env and a Markdown list of what changed and which services restart.
"""
import argparse
import datetime
import json
import re
import sys
import urllib.request

SERVICES = {
    'POSTGRES': ('postgres', lambda line: rf'{re.escape(line)}\.(\d+)', 'The database restarts.'),
    'RABBITMQ': ('rabbitmq', lambda line: rf'{re.escape(line)}\.(\d+)\.(\d+)-management', 'RabbitMQ restarts.'),
    'TRAEFIK': ('traefik', lambda line: rf'v{re.escape(line)}\.(\d+)\.(\d+)', 'Traefik restarts: a short outage of the public entry point.'),
    'RESPONDER': ('python', lambda line: rf'{re.escape(line)}\.(\d+)-alpine', 'The certificate responder restarts.'),
}
SETTLING_DAYS = 7


def read_env(path):
    with open(path) as handle:
        return dict(line.strip().split('=', 1) for line in handle if '=' in line)


def fetch_tags(repository, line_prefix):
    url = f'https://hub.docker.com/v2/repositories/library/{repository}/tags?page_size=100&name={line_prefix}'
    with urllib.request.urlopen(url, timeout=30) as response:
        return json.load(response)['results']


def parse_time(value):
    return datetime.datetime.fromisoformat(value.replace('Z', '+00:00'))


def choose(tags, pattern, now, allow_young):
    best = None
    for tag in tags:
        match = re.fullmatch(pattern, tag['name'])
        if not match or not tag.get('digest'):
            continue
        young = now - parse_time(tag['last_updated']) < datetime.timedelta(days=SETTLING_DAYS)
        if young and not allow_young:
            continue
        key = tuple(int(part) for part in match.groups())
        if best is None or key > best[0]:
            best = (key, tag)
    return best[1] if best else None


def resolve(lines, previous, previous_lines, tags_for, now, allow_young):
    images, notes = {}, []
    for key, (repository, pattern_for, restart) in SERVICES.items():
        name = f'{key}_IMAGE'
        old = previous.get(name)
        if old is None:
            continue
        if previous_lines is None or previous_lines.get(key) != lines[key]:
            images[name] = old
            continue
        tag = choose(tags_for(repository, lines[key]), pattern_for(lines[key]), now, key in allow_young)
        new = f'{repository}@{tag["digest"]}' if tag else old
        images[name] = new
        if new != old:
            notes.append(f'- {repository} {tag["name"]}: {restart}')
    return images, notes


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--lines', required=True)
    parser.add_argument('--previous-env', required=True)
    parser.add_argument('--previous-lines')
    parser.add_argument('--env-out', required=True)
    parser.add_argument('--notes-out', required=True)
    parser.add_argument('--tags-fixture', help='JSON {repository: [tags]} instead of the registry (tests)')
    parser.add_argument('--now', default=None)
    parser.add_argument('--allow-young', default='', help='comma separated keys, e.g. TRAEFIK, for a security fix')
    args = parser.parse_args()
    now = parse_time(args.now) if args.now else datetime.datetime.now(datetime.timezone.utc)
    fixture = json.load(open(args.tags_fixture)) if args.tags_fixture else None
    tags_for = (lambda repository, line: fixture[repository]) if fixture is not None else fetch_tags
    previous_lines = None
    if args.previous_lines:
        try:
            previous_lines = read_env(args.previous_lines)
        except FileNotFoundError:
            pass
    images, notes = resolve(read_env(args.lines), read_env(args.previous_env), previous_lines, tags_for, now,
                            {key for key in args.allow_young.split(',') if key})
    with open(args.env_out, 'w') as out:
        out.writelines(f'{name}={value}\n' for name, value in images.items())
    with open(args.notes_out, 'w') as out:
        out.write('\n'.join(notes) + ('\n' if notes else ''))
    return 0


if __name__ == '__main__':
    sys.exit(main())
