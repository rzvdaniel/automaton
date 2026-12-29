#!/usr/bin/env python3
"""Print the oldest server version this release can run next to on one database: itself after a new stop-first.txt line (ADR 0004)."""
import argparse
from pathlib import Path
import re


def changes(path):
    return {line.strip() for line in path.read_text().splitlines() if line.strip() and not line.startswith('#')}


def side_by_side_from(version, listed, previous):
    old_list, old_value = previous / 'stop-first.txt', previous / 'side-by-side-from'
    if not old_list.is_file() or not old_value.is_file() or changes(listed) - changes(old_list):
        return version
    value = old_value.read_text().strip()
    return value if re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+', value) else version


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--version', required=True)
    parser.add_argument('--list', required=True, type=Path)
    parser.add_argument('--previous', required=True, type=Path, help='Unpacked bundle of the previous release.')
    args = parser.parse_args()
    print(side_by_side_from(args.version, args.list, args.previous))
