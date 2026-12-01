#!/usr/bin/env python3
"""Prove the merged needs-install-check PRs together with one release check (#2019).

Usage:
  release-check-batch.py --repo owner/name --mode list|passed|failed
      [--run-url URL] [--release-run-url URL] [--failing-step STEP]

- list: print the merged PRs carrying needs-install-check (for the release check summary).
- passed: remove the label from each and comment on each PR with the run link.
- failed: comment on each PR with the failing step (labels stay) and move each linked issue to
  Inbox; nothing retries automatically (#2016).

Called by the install-check job of .github/workflows/server-release.yml. gh authentication comes from the
environment (AGENT_GH_TOKEN preferred, GH_TOKEN or GITHUB_TOKEN fallback); board moves need AGENT_GH_TOKEN
and only warn without it, like scripts/ci/report-install-check-failure.sh.
"""
import argparse
import importlib.util
import json
import os
import re
import subprocess
import sys
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("install_check_finish", TOOLS_DIR / "install-check-finish.py")
_icf = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_icf)

LABEL = "needs-install-check"


def _run_cmd(cmd: list[str], env: dict | None = None) -> tuple[int, str]:
    merged = dict(os.environ)
    if env:
        merged.update(env)
    proc = subprocess.run(cmd, capture_output=True, text=True, env=merged)
    return proc.returncode, (proc.stdout + proc.stderr).strip()


def gh_env() -> dict:
    """Env overlay so gh uses the best token available (AGENT_GH_TOKEN first)."""
    token = os.environ.get("AGENT_GH_TOKEN") or os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
    return {"GH_TOKEN": token} if token else {}


def labeled_prs(repo: str, run_cmd=_run_cmd) -> list[dict]:
    """Merged PRs still carrying the label: each is proven by this release check, or stays for the next."""
    rc, out = run_cmd(["gh", "pr", "list", "-R", repo, "--state", "merged",
                       "--label", LABEL, "-L", "200", "--json", "number,title,url,body"], gh_env())
    if rc != 0:
        raise RuntimeError(f"could not list {LABEL} PRs: {out}")
    try:
        return json.loads(out or "[]")
    except json.JSONDecodeError:
        raise RuntimeError(f"could not parse {LABEL} PR list: {out[:200]}")


def summary(prs: list[dict]) -> str:
    lines = ["### Install and upgrade PRs proven by this release check"]
    if not prs:
        lines.append(f"None: no merged PR carries `{LABEL}`.")
    for pr in prs:
        lines.append(f"- [#{pr['number']}]({pr['url']}): {pr.get('title') or '(no title)'}")
    return "\n".join(lines)


def _safe(text: str) -> str:
    return re.sub(r"\s+", " ", text or "").replace("`", "'").strip()[:200]


def finish_passed(repo: str, run_url: str, run_cmd=_run_cmd) -> int:
    """Remove the label from each batched PR and comment with the run link. Return the exit code."""
    prs = labeled_prs(repo, run_cmd=run_cmd)
    if not prs:
        print(f"No merged PR carries `{LABEL}`; nothing to clear.")
        return 0
    failed = []
    for pr in prs:
        num = str(pr["number"])
        rc, out = run_cmd(["gh", "pr", "edit", num, "-R", repo, "--remove-label", LABEL], gh_env())
        if rc != 0:
            print(f"Could not remove {LABEL} from PR #{num}: {out}")
            failed.append(num)
            continue
        msg = (f"Release install check passed ({run_url}): this install/upgrade change is proven; "
               f"removed `{LABEL}`.")
        rc, out = run_cmd(["gh", "pr", "comment", num, "-R", repo, "--body", msg], gh_env())
        if rc != 0:
            print(f"Could not comment on PR #{num}: {out}")
            failed.append(num)
        else:
            print(f"PR #{num}: cleared {LABEL}.")
    return 1 if failed else 0


def move_issue_to_inbox(repo: str, issue: str, run_cmd=_run_cmd, tools_dir: Path = TOOLS_DIR) -> str:
    """Move the issue card to Inbox; return the one-line outcome (a warning when board auth is missing)."""
    token = os.environ.get("AGENT_GH_TOKEN")
    if not token:
        return f"AGENT_GH_TOKEN is not set; move #{issue} to Inbox by hand."
    env = {"GH_TOKEN": token, "AGENT_GH": "gh"}
    if os.environ.get("AGENT_BOARD"):
        env["AGENT_BOARD"] = os.environ["AGENT_BOARD"]
    rc, out = run_cmd(["bash", str(tools_dir / "agent-board.sh"), "move", repo, issue, "Inbox"], env)
    return f"Moved #{issue} to Inbox." if rc == 0 else f"Failed to move #{issue} to Inbox: {_safe(out)}."


def finish_failed(repo: str, run_url: str, release_run_url: str, failing_step: str,
                  run_cmd=_run_cmd, tools_dir: Path = TOOLS_DIR) -> int:
    """Comment on each batched PR with the failing step and move each linked issue to Inbox. No retry."""
    prs = labeled_prs(repo, run_cmd=run_cmd)
    if not prs:
        print(f"No merged PR carries `{LABEL}`; nothing to report.")
        return 0
    link = run_url or release_run_url or "see the release run"
    failed = []
    for pr in prs:
        num = str(pr["number"])
        issue = _icf.extract_issue_number(pr.get("body") or "")
        inbox = move_issue_to_inbox(repo, issue, run_cmd=run_cmd, tools_dir=tools_dir) if issue else ""
        msg = (f"Release install check failed: {link}\n"
               f"Failing step: `{_safe(failing_step) or 'unknown step (see workflow run)'}`\n"
               f"`{LABEL}` stays: this change is proven by a later release check. "
               f"Nothing retries automatically (#2016). {inbox}".rstrip())
        rc, out = run_cmd(["gh", "pr", "comment", num, "-R", repo, "--body", msg], gh_env())
        if rc != 0:
            print(f"Could not comment on PR #{num}: {out}")
            failed.append(num)
            continue
        if issue:
            rc, out = run_cmd(["gh", "issue", "comment", issue, "-R", repo, "--body", msg], gh_env())
            if rc != 0:
                print(f"Could not comment on issue #{issue}: {out}")
                failed.append(num)
                continue
        print(f"PR #{num}: reported the failure." + ("" if issue else " (no linked issue)"))
    return 1 if failed else 0


def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", required=True)
    ap.add_argument("--mode", required=True, choices=("list", "passed", "failed"))
    ap.add_argument("--run-url", default="")
    ap.add_argument("--release-run-url", default="")
    ap.add_argument("--failing-step", default="")
    a = ap.parse_args(argv)
    if a.mode == "list":
        print(summary(labeled_prs(a.repo)))
        return 0
    if a.mode == "passed":
        if not a.run_url:
            print("--run-url is required with --mode passed")
            return 2
        return finish_passed(a.repo, a.run_url)
    return finish_failed(a.repo, a.run_url, a.release_run_url, a.failing_step)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
