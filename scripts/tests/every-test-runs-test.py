#!/usr/bin/env python3
"""Every test script is run by a workflow, so splitting or moving a job cannot drop one unseen."""
import re
import subprocess
import sys
from pathlib import Path

repo = Path(__file__).resolve().parents[2]
files = subprocess.run(["git", "ls-files", "scripts/tests", ".agents/tools"], cwd=repo, capture_output=True, text=True, check=True).stdout.split()
tests = [f for f in files if re.search(r"(^|/)(test[-_][^/]*|[^/]*-test)\.(sh|py|mjs)$", f)
         and f != ".agents/tools/test-server-cleanup.py"]  # a tool that cleans the test server, not a test
steps = "\n".join(line for p in sorted((repo / ".github/workflows").glob("*.yml")) for line in p.read_text(encoding="utf-8").splitlines()
                  if not line.lstrip().startswith("#"))


def missing(names, text):
    return [name for name in names if not re.search(rf"(?<![\w/.-]){re.escape(name)}(?![\w.-])", text)]


assert missing(["scripts/tests/a-test.sh"], "- run: bash scripts/tests/a-test.sh") == []
assert missing(["scripts/tests/a-test.sh"], "- run: bash scripts/tests/aa-test.sh") == ["scripts/tests/a-test.sh"]
lost = missing(tests, steps)
if lost or len(tests) < 40:
    print(f"{len(tests)} test scripts found; no workflow runs:\n" + "\n".join(lost))
    sys.exit(1)
print(f"ok: a workflow runs each of the {len(tests)} test scripts")
