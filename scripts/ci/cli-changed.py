#!/usr/bin/env python3
"""Exit 0 when the CLI differs from the newest one on NuGet, 3 when it does not (#2995).

Compares with the commit that NuGet records for that package, not with a server tag: a tag exists
also for a release whose checks failed, and that release published no CLI.
Usage: cli-changed.py <commit> [package address]
"""
import json, re, subprocess, sys, time, urllib.request

PATHS = ["src/Automaton.Cli", "src/Automaton.Core"]
ADDRESS = "https://api.nuget.org/v3-flatcontainer/automaton.cli"


def read(url, tries=4):
    for attempt in range(1, tries + 1):
        try:
            with urllib.request.urlopen(url, timeout=20) as answer:
                return answer.read().decode("utf-8-sig")
        except OSError as error:
            if attempt == tries:
                sys.exit(f"::error::Could not read {url}: {error}")
            time.sleep(attempt)


def newest(versions):
    stable = [v for v in versions if re.fullmatch(r"\d+(\.\d+)+", v)]
    return max(stable, key=lambda v: [int(part) for part in v.split(".")], default=None)


def main(commit, address=ADDRESS):
    version = newest(json.loads(read(f"{address}/index.json"))["versions"])
    if version is None:
        print("No CLI is on NuGet yet.")
        return 0
    found = re.search(r'<repository\b[^>]*\bcommit="([0-9a-f]{40})"', read(f"{address}/{version}/automaton.cli.nuspec"))
    if not found:
        print(f"CLI {version} on NuGet does not say which commit it was built from.")
        return 0
    built = found.group(1)
    diff = subprocess.run(["git", "diff", "--quiet", built, commit, "--", *PATHS]).returncode
    if diff == 0:
        print(f"The CLI and contract are unchanged since CLI {version} ({built[:9]}); the NuGet CLI stays as it is.")
        return 3
    print(f"The CLI or contract changed since CLI {version} ({built[:9]})." if diff == 1
          else f"Commit {built[:9]} of CLI {version} is not in this repository, so nothing can be compared.")
    return 0


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:]))
