#!/usr/bin/env python3
"""Keep open agent PRs moving: update failing branches behind their base, rerun flaky checks once, escalate the rest.

For every open agent PR (author rzvdaniel or rzvdaniel-bot, same repository, branch `agent/...`):
- failed checks and behind its base -> merge the base into the branch (update-branch API), since a fix there may help.
  Without failed checks the branch is left alone: an update drops its approvals and reruns CI (#2960);
- failed checks, first time on this commit -> rerun the failed runs once, leave a marker comment;
- failed checks again on the same commit, or a merge conflict -> comment on the PR and the linked
  issue and move the linked card to Inbox (once per commit and reason).

Out of scope: merging, and review queueing (#2069). The `merge-gate` check never triggers a rerun
or an escalation: rerunning it cannot change its verdict, and a missing review is #2069's job.
Checks still running, and a mergeability GitHub is still computing, mean "wait for the next run".

Usage:
  python3 .agents/tools/pr-sweeper.py [--repo owner/name] [--pr N] [--apply]
  python3 .agents/tools/pr-sweeper.py --pr N --apply --follow-up-minutes 25
Default is a dry run: print what it would do. Needs an authenticated `gh` with repo and project
access (on the agent runners: the machine login; a workflow GITHUB_TOKEN cannot move user-board cards).

After updating a branch, the failure that triggered this run belongs to a stale commit, so a
single pass never reruns in the same pass as an update. --follow-up-minutes N (for targeted
--pr runs) waits up to N minutes for the new commit's checks to settle and then sweeps the PR
again, so one run can show update plus rerun. Full sweeps leave this off: the daily and
after-merge triggers follow up soon enough.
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
AGENT_BRANCH = re.compile(r"^agent/")
BRANCH_ISSUE = re.compile(r"^agent/(\d+)-")
ISSUE_REF = re.compile(r"\b(?:Part of|Refs|Closes|Fixes)\s+#(\d+)\b", re.I)
RUN_ID = re.compile(r"/actions/runs/(\d+)(?:/|$)")
RERAN = re.compile(r"<!-- pr-sweeper: reran ([0-9a-f]{4,40}) -->")
# Check conclusions worth one rerun. `cancelled` is usually a superseded run, `action_required`
# needs a person (fork approvals; agent PRs are same-repo), and the rest are not failures.
FAILED_CONCLUSIONS = {"failure", "timed_out"}
IGNORED_CHECKS = {"merge-gate"}


def gh(*args):
    done = subprocess.run(["gh", *args], capture_output=True, text=True, encoding="utf-8")
    if done.returncode != 0:
        raise RuntimeError(f"gh {' '.join(args[:4])} failed: {(done.stderr or done.stdout).strip()[:200]}")
    return done.stdout


def api(path, *extra):
    return json.loads(gh("api", path, *extra) or "null")


def is_agent_pr(pr):
    """True for an open same-repo PR by an agent login on an `agent/...` branch."""
    if pr.get("state", "OPEN").upper() != "OPEN":
        return False
    if pr.get("isCrossRepository"):
        return False
    if (pr.get("author") or {}).get("login") not in TRUSTED_AUTHORS:
        return False
    return bool(AGENT_BRANCH.match(pr.get("headRefName") or ""))


def linked_issue(branch, body):
    """The issue number from the `agent/<N>-` branch prefix, else the first body reference, else None."""
    m = BRANCH_ISSUE.match(branch or "")
    if m:
        return m.group(1)
    m = ISSUE_REF.search(body or "")
    return m.group(1) if m else None


def failed_checks(runs):
    """[(name, run_id|None)] for failed latest check runs, minus the merge gate. Pure."""
    out = []
    for run in runs or []:
        if run.get("status") != "completed":
            continue
        if (run.get("conclusion") or "").lower() not in FAILED_CONCLUSIONS:
            continue
        name = run.get("name") or "unknown check"
        if name in IGNORED_CHECKS:
            continue
        m = RUN_ID.search(run.get("html_url") or "")
        out.append((name, m.group(1) if m else None))
    # One entry per check name; filter=latest can still return a check twice (two suites).
    return sorted(set(out))


def in_flight(runs):
    """True when any latest check run has not completed yet. Pure."""
    return any((run.get("status") or "") != "completed" for run in runs or [])


def reran_sha(bodies):
    """The commit the sweeper last reran on this PR, from its marker comments, or None. Pure."""
    found = None
    for body in bodies or []:
        for m in RERAN.finditer(body or ""):
            found = m.group(1)
    return found


def escalated_marker(sha, reason):
    return f"<!-- pr-sweeper: escalated {sha} {reason} -->"


def decide(merge_state, behind, failed, flying, head_sha, reran, escalated):
    """Return (action, reason). Pure; `failed` is [(name, run_id|None)], `reran` the reran_sha()."""
    if (merge_state or "unknown") == "dirty":
        if escalated:
            return ("nothing", "conflict already escalated on this commit")
        return ("conflict", "merge conflict with the base branch")
    if (merge_state or "unknown") == "unknown":
        return ("nothing", "GitHub is still computing mergeability")
    if flying:
        return ("nothing", "checks still running")
    if failed:
        if behind:
            return ("update", "checks failed and the branch is behind the base branch")
        if reran == head_sha:
            if escalated:
                return ("nothing", "second failure already escalated on this commit")
            return ("escalate", "failed again on the same commit after a rerun")
        return ("rerun", "first failure on this commit")
    return ("nothing", "clean")


def short(sha):
    return (sha or "")[:12]


def wait_for_settled(repo, number, old_head, minutes):
    """Poll until the PR head changes and its checks settle; return the new head, or "" on timeout."""
    deadline = time.time() + minutes * 60
    head = old_head
    while time.time() < deadline:
        try:
            head = api(f"repos/{repo}/pulls/{number}").get("head", {}).get("sha") or head
            if head == old_head:
                time.sleep(15)
                continue
            runs = api(f"repos/{repo}/commits/{head}/check-runs?filter=latest&per_page=100").get("check_runs", [])
        except (RuntimeError, ValueError, AttributeError):
            time.sleep(30)
            continue
        if runs and not in_flight(runs):
            return head
        time.sleep(30)
    return ""


def sweep_pr(repo, pr, apply, run_url="", follow_up_minutes=0):
    """Sweep one PR dict from list_open_prs(). Returns an error string, or "" on success."""
    number = str(pr["number"])
    branch = pr.get("headRefName") or ""
    head = pr.get("headRefOid") or ""
    base = pr.get("baseRefName") or "main"
    tag = f"PR #{number} ({branch} @ {short(head)})"
    try:
        details = api(f"repos/{repo}/pulls/{number}")
        merge_state = (details.get("mergeable_state") or "unknown").lower()
        compare = api(f"repos/{repo}/compare/{base}...{head}?per_page=1")
        behind = (compare.get("behind_by") or 0) > 0
        runs = api(f"repos/{repo}/commits/{head}/check-runs?filter=latest&per_page=100").get("check_runs", [])
        bodies = [c.get("body") or "" for page in api(f"repos/{repo}/issues/{number}/comments?per_page=100", "--paginate", "--slurp") or [] for c in page
                  if (c.get("user") or {}).get("login") in TRUSTED_AUTHORS]
    except (RuntimeError, ValueError, AttributeError) as error:
        return f"{tag}: ERROR reading PR state: {error}"
    failed = failed_checks(runs)
    flying = in_flight(runs)
    reran = reran_sha(bodies)
    reason_for_marker = "conflict" if merge_state == "dirty" else "checks"
    escalated = escalated_marker(head, reason_for_marker) in " ".join(bodies)
    action, reason = decide(merge_state, behind, failed, flying, head, reran, escalated)
    issue = linked_issue(branch, pr.get("body") or "")

    if action == "nothing":
        print(f"{tag}: nothing ({reason}).")
        return ""
    if not apply:
        extra = f" -> issue #{issue} to Inbox" if action in ("conflict", "escalate") and issue else ""
        names = f" [{', '.join(n for n, _ in failed)}]" if failed and action in ("rerun", "escalate") else ""
        print(f"{tag}: would {action}{names} ({reason}){extra}.")
        return ""

    if action == "update":
        try:
            api(f"repos/{repo}/pulls/{number}/update-branch", "-X", "PUT", "-f", f"expected_head_sha={head}")
        except RuntimeError as error:
            return f"{tag}: ERROR updating branch: {error}"
        print(f"{tag}: updated with {base}.")
        if follow_up_minutes > 0:
            print(f"{tag}: waiting up to {follow_up_minutes}m for the new checks to settle...")
            new_head = wait_for_settled(repo, number, head, follow_up_minutes)
            if not new_head:
                print(f"{tag}: follow-up timed out; the next sweep continues.")
                return ""
            again = dict(pr, headRefOid=new_head)
            print(f"{tag}: follow-up sweep at {short(new_head)}:")
            return sweep_pr(repo, again, apply, run_url)
        return ""
    if action == "rerun":
        errors = []
        run_names = {}
        for name, run_id in failed:
            run_names.setdefault(run_id, []).append(name)
        for run_id, run_checks in run_names.items():
            if not run_id:
                errors.append(f"{', '.join(run_checks)}: no workflow run to rerun")
                continue
            try:
                gh("run", "rerun", run_id, "-R", repo, "--failed")
            except RuntimeError as error:
                errors.append(f"{', '.join(run_checks)}: {error}")
        names = ", ".join(n for n, _ in failed)
        marker = f"<!-- pr-sweeper: reran {head} -->"
        body = (f"{marker}\nPR sweeper reran the failed checks ({names}) on {short(head)}. "
                "If they fail again on this commit, the linked card moves to Inbox.")
        try:
            gh("pr", "comment", number, "-R", repo, "--body", body)
        except RuntimeError as error:
            errors.append(f"comment: {error}")
        if errors:
            return f"{tag}: ERROR rerunning: {'; '.join(errors)}"
        print(f"{tag}: reran {names}.")
        return ""
    # conflict / escalate
    if action == "conflict":
        what = f"has a merge conflict with `{base}`"
    else:
        what = "failed again on the same commit after the sweeper's rerun: " + ", ".join(n for n, _ in failed)
    marker = escalated_marker(head, reason_for_marker)
    msg = (f"{marker}\nPR sweeper: PR #{number} {what} (head {short(head)}).\n"
           + (f"Sweeper run: {run_url}\n" if run_url else "")
           + ("Nothing else retries automatically: the card stays stopped until a person fixes it "
               "or starts Agent issue again.\n"))
    errors = []
    if issue:
        done = subprocess.run(["bash", str(TOOLS_DIR / "agent-board.sh"), "move", repo, issue, "Inbox"],
                              capture_output=True, text=True, encoding="utf-8")
        if done.returncode == 0:
            msg += f"Moved #{issue} to Inbox."
        else:
            err = (done.stderr or done.stdout).strip()[:150]
            msg += f"Failed to move #{issue} to Inbox ({err})."
            errors.append(f"board move: {err}")
        try:
            gh("issue", "comment", issue, "-R", repo, "--body", msg)
        except RuntimeError as error:
            errors.append(f"issue comment: {error}")
    else:
        msg += "No linked issue found, so no card was moved."
    try:
        gh("pr", "comment", number, "-R", repo, "--body", msg)
    except RuntimeError as error:
        errors.append(f"PR comment: {error}")
    if errors:
        return f"{tag}: ERROR escalating: {'; '.join(errors)}"
    print(f"{tag}: escalated ({what.split(':')[0]})" + (f", #{issue} to Inbox" if issue else ", no linked issue") + ".")
    return ""


def list_open_prs(repo):
    return json.loads(gh("pr", "list", "-R", repo, "--state", "open", "--limit", "100",
                          "--json", "number,title,body,author,headRefName,headRefOid,baseRefName,"
                                    "isCrossRepository") or "[]")


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--repo", default="rzvdaniel/automaton")
    p.add_argument("--pr", default="", help="sweep only this PR number (testing)")
    p.add_argument("--apply", action="store_true", help="change things (default is a dry run)")
    p.add_argument("--run-url", default="", help="sweeper run URL, quoted in escalation comments")
    p.add_argument("--follow-up-minutes", type=int, default=0,
                   help="after an update, wait up to N minutes for the new checks and sweep again")
    a = p.parse_args(argv)
    if a.pr and not re.fullmatch(r"\d+", a.pr):
        print(f"bad --pr value: {a.pr}")
        return 2
    if a.follow_up_minutes and not a.pr:
        print("--follow-up-minutes needs --pr (full sweeps never wait).")
        return 2
    try:
        prs = list_open_prs(a.repo)
    except RuntimeError as error:
        print(f"pr-sweeper: ERROR listing PRs: {error}")
        return 1
    if a.pr:
        prs = [pr for pr in prs if str(pr.get("number")) == a.pr]
        if not prs:
            print(f"pr-sweeper: no open PR #{a.pr} in {a.repo}.")
            return 1
        if not is_agent_pr(prs[0]):
            print(f"pr-sweeper: refusing: PR #{a.pr} is not an open agent PR.")
            return 1
    else:
        prs = [pr for pr in prs if is_agent_pr(pr)]
    print(f"pr-sweeper: {len(prs)} open agent PR(s) in {a.repo}   mode: {'APPLY' if a.apply else 'dry run'}")
    errors = 0
    for pr in sorted(prs, key=lambda item: item["number"]):
        err = sweep_pr(a.repo, pr, a.apply, a.run_url, a.follow_up_minutes)
        if err:
            print(err)
            errors += 1
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
