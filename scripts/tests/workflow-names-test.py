#!/usr/bin/env python3
"""Every workflow_run trigger names an existing workflow, and the old release workflow name is gone (#2301)."""
import re
import subprocess
import sys
from pathlib import Path

repo = Path(__file__).resolve().parents[2]
workflows = sorted((repo / ".github/workflows").glob("*.yml"))
names = {re.search(r"^name:\s*(.+?)\s*$", p.read_text(), re.M).group(1).strip("'\"") for p in workflows}

errors = []
for p in workflows:
    for m in re.finditer(r"^\s*workflows:\s*\[(.*?)\]", p.read_text(), re.M):
        for ref in re.findall(r"""['"]([^'"]+)['"]""", m.group(1)):
            if ref not in names:
                errors.append(f"{p.name}: workflow_run names '{ref}', no workflow has that name")

old = "Publish Automaton " + "Server"
hits = subprocess.run(["git", "grep", "-n", old, "--", "."], cwd=repo, capture_output=True, text=True).stdout.strip()
if hits:
    errors.append(f"live references to '{old}':\n{hits}")

if errors:
    print("\n".join(errors))
    sys.exit(1)
print(f"ok: {len(workflows)} workflows, all workflow_run entries resolve, no '{old}' left")
