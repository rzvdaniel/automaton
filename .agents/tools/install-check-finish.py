#!/usr/bin/env python3
"""Finish an agent PR when its branch Release install check workflow completes.

Usage:
  install-check-finish.py --repo owner/name --branch <branch> --conclusion <conclusion> --run-id <id> --run-url <url>

While another branch check of the same head is queued or running, does nothing.
A "deferred" PR comment for the head (written by agent-issue-finish.sh, #2134) means this script owns the card:
it ends in Done (merged) or Inbox (anything else, with the reason), also when the PR was merged or closed by hand.
A failed PR lookup or board move fails the job.

When conclusion is "success", runs merge-gate.py --merge for the open PR on that branch.
Otherwise quotes the failing step(s) on the PR and linked issue and stops the card in Inbox:
nothing retries automatically, and only a person moves it back to Ready (#2016).
"""
import argparse
import json
import re
import subprocess
import sys
import time
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
TRUSTED_AUTHORS = {"rzvdaniel", "rzvdaniel-bot"}
ISSUE_REF = re.compile(r"\b(?:Part of|Refs|Closes|Fixes)\s+#(\d+)\b", re.I)


def extract_issue_number(body: str, branch: str = "") -> str | None:
    """Return the issue of an agent/<N>- branch, else the first linked issue number from the PR body, or None."""
    m = re.match(r"agent/(\d+)-", branch) or ISSUE_REF.search(body or "")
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


def find_pr(repo: str, branch: str, run_cmd=_run_cmd) -> dict | None:
    """The trusted PR of the branch (an open one first, else the newest), or None. Raises when GitHub cannot be read."""
    for attempt in range(3):
        if attempt:
            time.sleep(10 * attempt)
        rc, out = run_cmd([
            "gh", "pr", "list", "-R", repo,
            "--head", branch, "--state", "all",
            "--json", "number,body,author,state,headRefOid,isCrossRepository,comments",
        ])
        if rc == 0:
            try:
                prs = json.loads(out)
                break
            except json.JSONDecodeError:
                pass
    else:
        raise RuntimeError(f"gh pr list failed for branch {branch!r}")
    own_prs = [
        pr for pr in prs
        if not pr.get("isCrossRepository") and (pr.get("author") or {}).get("login") in TRUSTED_AUTHORS
    ]
    return next((pr for pr in own_prs if pr.get("state", "OPEN") == "OPEN"), own_prs[0] if own_prs else None)


def is_deferred(pr: dict) -> bool:
    """True when the agent finish step left this head commit to this script."""
    marker = f"<!-- automaton-deferred {pr.get('headRefOid')} "
    return any(
        (c.get("author") or {}).get("login") in TRUSTED_AUTHORS and marker in (c.get("body") or "")
        for c in pr.get("comments") or []
    )


def check_still_running(repo: str, head: str, run_id: str, run_cmd=_run_cmd) -> bool:
    if not head:
        return False
    rc, out = run_cmd([
        "gh", "run", "list", "-R", repo, "--workflow", "release-install-check.yml", "--commit", head,
        "--event", "workflow_dispatch", "--limit", "20", "--json", "databaseId,status",
    ])
    if rc != 0 or not out:
        return False
    try:
        runs = json.loads(out)
    except json.JSONDecodeError:
        return False
    return any(r.get("status") != "completed" and str(r.get("databaseId")) != str(run_id) for r in runs)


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
    try:
        pr = find_pr(repo, branch, run_cmd=run_cmd)
    except RuntimeError as e:
        print(f"install-check-finish: {e}; the card was not moved.", file=sys.stderr)
        return 1
    state = pr.get("state", "OPEN") if pr else ""
    if not pr or (state != "OPEN" and not is_deferred(pr)):
        print(f"install-check-finish: no open trusted PR for branch {branch!r}; nothing to do.")
        return 0

    pr_num = str(pr["number"])
    issue_num = extract_issue_number(pr.get("body") or "", branch)
    if state == "MERGED":
        msg = f"PR #{pr_num} was already merged when its branch install check completed ({run_url})."
        return finish_in_done(repo, issue_num, pr_num, msg, run_cmd, tools_dir)
    if state != "OPEN":
        msg = f"PR #{pr_num} was closed without merging; branch install check: {conclusion} ({run_url}).\n"
        return stop_in_inbox(repo, issue_num, pr_num, msg, run_cmd, tools_dir)

    pr_head_sha = pr.get("headRefOid") or ""
    if head_sha and pr_head_sha and head_sha != pr_head_sha:
        print(f"install-check-finish: stale run SHA {head_sha[:12]} != PR head {pr_head_sha[:12]}; ignoring.")
        return 0

    deferred = is_deferred(pr)
    if conclusion == "cancelled" and not deferred:
        print(f"install-check-finish: run {run_id} on {branch!r} was cancelled; ignoring.")
        return 0
    if check_still_running(repo, pr_head_sha, run_id, run_cmd=run_cmd):
        print(f"install-check-finish: another branch check of {branch!r} is still running; waiting for it.")
        return 0

    if conclusion == "success":
        if deferred:
            # Nobody else waits any more: let the other checks of the commit finish before the gate judges.
            run_cmd(["timeout", "30m", "gh", "pr", "checks", pr_num, "-R", repo, "--watch"])
        rc, gate_out = run_cmd([
            sys.executable, str(tools_dir / "merge-gate.py"),
            pr_num, "--repo", repo, "--merge",
        ])
        if rc == 0:
            msg = f"Branch install check passed ({run_url}); PR #{pr_num} merged through the gate."
            if deferred:
                return finish_in_done(repo, issue_num, pr_num, msg, run_cmd, tools_dir)
            run_cmd(["gh", "pr", "comment", pr_num, "-R", repo, "--body", msg])
            if issue_num:
                run_cmd(["gh", "issue", "comment", issue_num, "-R", repo, "--body", msg])
            print(msg)
            return 0
        if deferred and issue_num:
            msg = (
                f"Branch install check passed ({run_url}), but the merge gate fails for PR #{pr_num}:\n\n"
                f"```\n{gate_out}\n```\n"
            )
            return stop_in_inbox(repo, issue_num, pr_num, msg, run_cmd, tools_dir)
        lines = [l.strip() for l in gate_out.splitlines()]
        failing = [l for l in lines if l.startswith(("FAIL ", "WAIT "))]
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
        "Nothing retries automatically: the card stays stopped until a person moves it back to Ready for agents (#2016).\n"
    )
    return stop_in_inbox(repo, issue_num, pr_num, msg, run_cmd, tools_dir)


def finish_in_done(repo: str, issue_num: str | None, pr_num: str, msg: str, run_cmd, tools_dir: Path) -> int:
    """Move the card of a merged deferred PR to Done; say so and fail when the board call fails."""
    board_rc = 0
    if issue_num:
        board_rc, _ = run_cmd(["bash", str(tools_dir / "agent-board.sh"), "move", repo, issue_num, "Done"])
        if board_rc:
            msg += f"\nFailed to move #{issue_num} to Done (exit {board_rc})."
        run_cmd(["gh", "issue", "comment", issue_num, "-R", repo, "--body", msg])
        run_cmd(["bash", str(tools_dir / "agent-board.sh"), "kick", repo, issue_num])
    run_cmd(["gh", "pr", "comment", pr_num, "-R", repo, "--body", msg])
    print(msg)
    return 1 if board_rc else 0


def stop_in_inbox(repo: str, issue_num: str | None, pr_num: str, msg: str, run_cmd, tools_dir: Path) -> int:
    """Move the card to Inbox (it needs the owner) and say why on the issue and the PR."""
    board_rc = 0
    if issue_num:
        board_rc, _ = run_cmd(["bash", str(tools_dir / "agent-board.sh"), "move", repo, issue_num, "Inbox"])
        if board_rc == 0:
            msg += f"Moved #{issue_num} to Inbox. @rzvdaniel"
        else:
            msg += f"Failed to move #{issue_num} to Inbox (exit {board_rc})."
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
