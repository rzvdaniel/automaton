#!/usr/bin/env python3
"""Finish an agent PR when its branch Release install check workflow completes.

Usage:
  install-check-finish.py --repo owner/name --branch agent/... --conclusion <conclusion> --run-id <id> --run-url <url>

When conclusion is "success", runs merge-gate.py --merge for the open PR on that branch.
Otherwise quotes the failing step(s) on the PR and linked issue and moves the card back to Ready for agents.
"""
import argparse
import json
import re
import subprocess
import sys
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
TRUSTED_AUTHORS = {"rzvdaniel", "rzvdaniel-bot"}
ISSUE_REF = re.compile(r"\b(?:Part of|Refs|Closes|Fixes)\s+#(\d+)\b", re.I)


def extract_issue_number(body: str) -> str | None:
    """Return the first linked issue number from a PR body, or None."""
    m = ISSUE_REF.search(body or "")
    return m.group(1) if m else None


def extract_failing_steps(jobs_data: dict) -> str:
    """Return a concise summary of failing jobs and steps from `gh run view --json jobs`."""
    failing = []
    for job in jobs_data.get("jobs", []):
        job_conclusion = (job.get("conclusion") or "").lower()
        if job_conclusion in ("", "success", "skipped", "neutral"):
            continue
        job_name = job.get("name") or "unknown job"
        bad_steps = [
            f"{s.get('name') or 'unknown step'} ({s.get('conclusion')})"
            for s in job.get("steps", [])
            if (s.get("conclusion") or "").lower() not in ("", "success", "skipped", "neutral")
        ]
        if bad_steps:
            failing.append(f"{job_name}: {', '.join(bad_steps)}")
        else:
            failing.append(f"{job_name} ({job_conclusion})")
    return "; ".join(failing) if failing else "unknown step (see workflow run)"


def _run_cmd(cmd: list[str]) -> tuple[int, str]:
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if "--json" in cmd:
        return proc.returncode, proc.stdout.strip()
    return proc.returncode, (proc.stdout + proc.stderr).strip()


def find_open_pr(repo: str, branch: str, run_cmd=_run_cmd) -> dict | None:
    rc, out = run_cmd([
        "gh", "pr", "list", "-R", repo,
        "--head", branch, "--state", "open",
        "--json", "number,body,author,headRefOid,isCrossRepository",
    ])
    if rc != 0 or not out:
        return None
    try:
        prs = json.loads(out)
    except json.JSONDecodeError:
        return None
    for pr in prs:
        if pr.get("isCrossRepository"):
            continue
        login = (pr.get("author") or {}).get("login")
        if login in TRUSTED_AUTHORS:
            return pr
    return None


def fetch_failing_steps(repo: str, run_id: str, run_cmd=_run_cmd) -> str:
    if not run_id:
        return "unknown step (see workflow run)"
    rc, out = run_cmd(["gh", "run", "view", str(run_id), "-R", repo, "--json", "jobs"])
    if rc != 0 or not out:
        return "unknown step (see workflow run)"
    try:
        return extract_failing_steps(json.loads(out))
    except json.JSONDecodeError:
        return "unknown step (see workflow run)"


def finish_install_check(
    repo: str,
    branch: str,
    conclusion: str,
    run_id: str,
    run_url: str,
    head_sha: str = "",
    run_cmd=_run_cmd,
    tools_dir: Path = TOOLS_DIR,
) -> int:
    if not branch.startswith("agent/"):
        print(f"install-check-finish: branch {branch!r} is not an agent/* branch; ignoring.")
        return 0

    if conclusion == "cancelled":
        print(f"install-check-finish: run {run_id} on {branch!r} was cancelled; ignoring.")
        return 0

    pr = find_open_pr(repo, branch, run_cmd=run_cmd)
    if not pr:
        print(f"install-check-finish: no open trusted PR for branch {branch!r}; nothing to do.")
        return 0

    pr_head_sha = pr.get("headRefOid") or ""
    if head_sha and pr_head_sha and head_sha != pr_head_sha:
        print(f"install-check-finish: stale run SHA {head_sha[:12]} != PR head {pr_head_sha[:12]}; ignoring.")
        return 0

    pr_num = str(pr["number"])
    issue_num = extract_issue_number(pr.get("body") or "")

    if conclusion == "success":
        rc, gate_out = run_cmd([
            sys.executable, str(tools_dir / "merge-gate.py"),
            pr_num, "--repo", repo, "--merge",
        ])
        if rc == 0:
            msg = f"Branch install check passed ({run_url}); PR #{pr_num} merged through the gate."
            run_cmd(["gh", "pr", "comment", pr_num, "-R", repo, "--body", msg])
            if issue_num:
                run_cmd(["gh", "issue", "comment", issue_num, "-R", repo, "--body", msg])
            print(msg)
            return 0
        lines = [l.strip() for l in gate_out.splitlines()]
        failing = [l for l in lines if l.startswith("FAIL ")]
        if failing and any(l.startswith("PASS") and "install-check" in l for l in lines) \
                and not any("install-check" in l for l in failing):
            waiting = "\n".join(failing)
            msg = (
                f"Install check passed ({run_url}); still waiting for:\n\n```\n{waiting}\n```\n\n"
                "The agent's finish step merges once these pass."
            )
            run_cmd(["gh", "pr", "comment", pr_num, "-R", repo, "--body", msg])
            print(msg)
            return 0
        msg = (
            f"Branch install check passed ({run_url}), but the merge gate still fails for PR #{pr_num}:\n\n"
            f"```\n{gate_out}\n```"
        )
        run_cmd(["gh", "pr", "comment", pr_num, "-R", repo, "--body", msg])
        print(msg)
        return 1

    failing = fetch_failing_steps(repo, run_id, run_cmd=run_cmd)
    safe_failing = re.sub(r"\s+", " ", failing).replace("`", "'").strip()[:200]
    msg = (
        f"Branch install check failed ({conclusion}): {run_url}\n"
        f"Failing step (untrusted workflow metadata): `{safe_failing}`\n"
    )
    board_rc = 0
    if issue_num:
        board_rc, _ = run_cmd(["bash", str(tools_dir / "agent-board.sh"), "move", repo, issue_num, "Ready for agents"])
        if board_rc == 0:
            msg += f"Moved #{issue_num} back to Ready for agents."
        else:
            msg += f"Failed to move #{issue_num} back to Ready for agents (exit {board_rc})."
        run_cmd(["gh", "issue", "comment", issue_num, "-R", repo, "--body", msg])
    run_cmd(["gh", "pr", "comment", pr_num, "-R", repo, "--body", msg])
    print(msg)
    return 0 if board_rc == 0 else 1


def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", required=True)
    ap.add_argument("--branch", required=True)
    ap.add_argument("--conclusion", required=True)
    ap.add_argument("--head-sha", default="")
    ap.add_argument("--run-id", default="")
    ap.add_argument("--run-url", default="")
    a = ap.parse_args(argv)
    return finish_install_check(
        repo=a.repo,
        branch=a.branch,
        conclusion=a.conclusion,
        head_sha=a.head_sha,
        run_id=a.run_id,
        run_url=a.run_url,
    )


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
