#!/usr/bin/env python3
"""Decide whether a server release is a pre-release (#2742) and add its notice to the release notes.

A release whose infrastructure-changes.md names a service is published as a pre-release, so customers do not find it
until the owner publishes it. Prints `prerelease` or `stable`; with a notice, the notes file is rewritten in place.
"""
import argparse
from pathlib import Path

START, END = '<!-- hold-back -->', '<!-- /hold-back -->'


def notice(services):
    return (f'{START}\n**Pre-release.** This release changes Traefik, RabbitMQ, PostgreSQL or the certificate responder, '
            'so it stays off customers\' update checks until it has run on our own servers. '
            f'Services that restart:\n\n{services}\n{END}\n\n')


def strip(text):
    head, found, rest = text.partition(START)
    return head + rest.partition(END)[2].lstrip('\n') if found else text


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--changes', required=True)
    parser.add_argument('--notes', required=True)
    args = parser.parse_args()
    changes = Path(args.changes)
    services = changes.read_text().strip() if changes.is_file() else ''
    if not services:
        print('stable')
        return
    notes = Path(args.notes)
    notes.write_text(notice(services) + strip(notes.read_text() if notes.is_file() else ''))
    print('prerelease')


if __name__ == '__main__':
    main()
