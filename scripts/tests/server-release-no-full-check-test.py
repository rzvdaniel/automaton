"""A release runs one check (#2372): server-release.yml starts no full install check; the nightly one ticks the card."""
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def read(name):
    with open(os.path.join(ROOT, ".github", "workflows", name), encoding="utf-8") as f:
        return f.read()


release = read("server-release.yml")
assert not re.search(r"depth\s*=\s*full", release), "server-release.yml must not dispatch a full check"
assert not re.search(r"gh workflow run release-install-check\.yml[^\n]*depth", release), "no depth dispatch of the install check"
assert not re.search(r"^  full-check:", release, re.M), "no full-check job"
assert "--step full-check" not in release
assert "--step full-check" in read("release-install-check.yml"), "the nightly full check ticks the card"
print("ok")
sys.exit(0)
