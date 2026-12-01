#!/usr/bin/env python3
"""Add the needs-install-check label when a merged PR touches install or upgrade paths (#2019).

Usage:
  install-check-label.py --repo owner/name --pr <number>

The install/upgrade paths come from merge-gate.py (INSTALL_UPGRADE_PATHS), the one definition. A PR that also
changes the install check itself still gets the label: the branch run proves the check change, the release
check proves the install/upgrade change. Prints what it did.
"""
import argparse
import importlib.util
import sys
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("merge_gate", TOOLS_DIR / "merge-gate.py")
gate = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(gate)

LABEL = "needs-install-check"


def _run_cmd(cmd: list[str]) -> tuple[int, str]:
    import subprocess

    proc = subprocess.run(cmd, capture_output=True, text=True)
    return proc.returncode, (proc.stdout + proc.stderr).strip()


def changed_files(repo: str, pr: str, run_cmd=_run_cmd) -> list[str]:
    rc, out = run_cmd(["gh", "pr", "view", str(pr), "-R", repo, "--json", "files", "-q", ".files[].path"])
    if rc != 0:
        raise RuntimeError(f"could not list files of PR #{pr}: {out}")
    return [line for line in out.splitlines() if line.strip()]


def label_pr(repo: str, pr: str, run_cmd=_run_cmd) -> str:
    """Add LABEL when the PR touches install/upgrade paths; return what was done."""
    files = changed_files(repo, pr, run_cmd=run_cmd)
    if not gate.touches_install_upgrade(files):
        return f"PR #{pr} touches no install or upgrade path; no label added."
    rc, out = run_cmd(["gh", "pr", "edit", str(pr), "-R", repo, "--add-label", LABEL])
    if rc != 0:
        raise RuntimeError(f"could not label PR #{pr}: {out}")
    return f"PR #{pr} touches install or upgrade paths; added {LABEL}."


def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", required=True)
    ap.add_argument("--pr", required=True)
    a = ap.parse_args(argv)
    print(label_pr(a.repo, a.pr))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
