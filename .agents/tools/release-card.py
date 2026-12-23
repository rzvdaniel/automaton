#!/usr/bin/env python3
"""One board card per release (#2303): the "Release X.Y.Z" issue with a checklist, moved by state.

Usage:
  release-card.py start   --version X.Y.Z [--run-url URL]
  release-card.py step    --version X.Y.Z --step published|verification|full-check --result success|failure|cancelled [--run-url URL]
  release-card.py deploy  --version X.Y.Z --result started|success|website-pending|failure|cancelled [--run-url URL]
Every command is safe to run twice: the state lives in the card body and a step is rewritten, never appended.
"""
import argparse
import importlib.util
import json
import os
import re
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
_spec = importlib.util.spec_from_file_location("release_summary", os.path.join(HERE, "release-summary.py"))
rs = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(rs)

MARKER = "<!-- release-card:"
STEPS = {
    "published": "Published after the quick check",
    "verification": "Test server verification",
    "full-check": "Full check",
}
# A release runs one check (the quick one); the full check is the nightly one, which ticks this step for its version.
PENDING_NOTE = {"full-check": "waiting for the nightly check"}
RESULT_STATE = {"success": "passed", "failure": "failed", "cancelled": "cancelled"}
BOARD_ITEM_URL = "https://github.com/{repo}/issues/{number}"
BOARD_TRIES = 10
BOARD_WAIT_SECONDS = 3
RELEASE_TITLE = re.compile(r"^Release (\d+\.\d+\.\d+)$")


def new_state(version: str) -> dict:
    return {"version": version, "steps": {k: {"state": "pending", "url": ""} for k in STEPS}, "deploy": "none", "deploy_url": "", "superseded_by": ""}


def parse_state(body: str, version: str) -> dict:
    m = re.search(re.escape(MARKER) + r" (\{.*?\}) -->", body or "")
    if m:
        try:
            state = json.loads(m.group(1))
            base = new_state(version)
            base.update(state)
            base["steps"] = {**new_state(version)["steps"], **state.get("steps", {})}
            return base
        except ValueError:
            pass
    return new_state(version)


def target_status(state: dict) -> tuple[str, str]:
    """Return (board column, headline) for a state."""
    if state["superseded_by"]:
        return "Done", f"superseded by {state['superseded_by']}"
    deploy = state["deploy"]
    if deploy == "deployed":
        return "Done", "deployed to production"
    if deploy == "deploying":
        return "Releasing", "deploying"
    if deploy == "website-pending":
        return "Inbox", "server deployed, website not updated (step: deploy)"
    if deploy in ("failed", "cancelled"):
        return "Inbox", f"deploy {'failed' if deploy == 'failed' else 'was cancelled'} (step: deploy)"
    for key, label in STEPS.items():
        s = state["steps"][key]["state"]
        if s in ("failed", "cancelled"):
            return "Inbox", f"{label} {s}"
    if all(state["steps"][k]["state"] == "passed" for k in STEPS):
        return "Verify", "ready to deploy"
    return "Releasing", "in progress"


def render_body(state: dict, repo: str) -> str:
    version = state["version"]
    column, headline = target_status(state)
    lines = [
        f"{MARKER} {json.dumps(state, separators=(',', ':'), sort_keys=True)} -->",
        f"Release card for [`server-v{version}`](https://github.com/{repo}/releases/tag/server-v{version}): **{headline}**.",
        "",
    ]
    for key, label in STEPS.items():
        s = state["steps"][key]
        box = "x" if s["state"] == "passed" else " "
        extra = f" ({PENDING_NOTE[key]})" if s["state"] == "pending" and key in PENDING_NOTE else "" if s["state"] in ("pending", "passed") else f" ({s['state']})"
        link = f" ([run]({s['url']}))" if s["url"] else ""
        lines.append(f"- [{box}] {label}{extra}{link}")
    deploy_labels = {"none": "", "deploying": " (deploying)", "deployed": "", "website-pending": " (server only, website not updated)", "failed": " (failed)", "cancelled": " (cancelled)"}
    link = f" ([run]({state['deploy_url']}))" if state["deploy_url"] else ""
    lines.append(f"- [{'x' if state['deploy'] == 'deployed' else ' '}] Deployed to production{deploy_labels[state['deploy']]}{link}")
    lines += ["", "The latest verification summary is posted below as a comment."]
    return "\n".join(lines) + "\n"


class CardClient(rs.SummaryClient):
    def __init__(self, gh_bin: str, board: str, board_tool: str):
        super().__init__(gh_bin)
        self.board = board
        self.board_tool = board_tool

    def get_issue(self, repo: str, number: int) -> dict:
        return json.loads(rs.run_cmd([self.gh_bin, "issue", "view", str(number), "-R", repo, "--json", "body,state"]))

    def edit_body(self, repo: str, number: int, body: str) -> None:
        proc = subprocess.run([self.gh_bin, "issue", "edit", str(number), "-R", repo, "--body-file", "-"],
                              input=body, capture_output=True, text=True, encoding="utf-8")
        if proc.returncode != 0:
            raise RuntimeError(f"issue edit failed: {(proc.stderr or '').strip()[:300]}")

    def close_issue(self, repo: str, number: int) -> None:
        rs.run_cmd([self.gh_bin, "issue", "close", str(number), "-R", repo])

    def unpin_if_pinned(self, repo: str, number: int) -> None:
        owner, name = repo.split("/", 1)
        nodes = self.graphql(rs.PINNED_QUERY, o=owner, r=name).get("data", {}).get("repository", {}).get("pinnedIssues", {}).get("nodes", [])
        if any(((n or {}).get("issue") or {}).get("number") == number for n in nodes):
            self.unpin_issue(repo, number)

    def comment(self, repo: str, number: int, body: str) -> None:
        rs.run_cmd([self.gh_bin, "issue", "comment", str(number), "-R", repo, "--body", body])

    def open_release_issues(self, repo: str) -> list[dict]:
        out = rs.run_cmd([self.gh_bin, "issue", "list", "-R", repo, "--state", "open", "--search", "Release in:title",
                          "--limit", "50", "--json", "number,title,author"])
        return [i for i in json.loads(out or "[]") if RELEASE_TITLE.match(i.get("title", "")) and rs._is_trusted_author((i.get("author") or {}).get("login"), None)]

    def move(self, repo: str, number: int, column: str) -> None:
        owner, num = self.board.split("/", 1)
        url = BOARD_ITEM_URL.format(repo=repo, number=number)
        rs.run_cmd([self.gh_bin, "project", "item-add", num, "--owner", owner, "--url", url])
        # GitHub lists a card that was just added only after a few seconds.
        for attempt in range(BOARD_TRIES):
            try:
                rs.run_cmd(["bash", self.board_tool, "move", repo, str(number), column])
                return
            except RuntimeError as error:
                if "not on board" not in str(error) or attempt == BOARD_TRIES - 1:
                    raise
                time.sleep(BOARD_WAIT_SECONDS)


def version_tuple(version: str) -> tuple[int, ...]:
    return tuple(int(p) for p in re.match(r"\d+\.\d+\.\d+", version).group(0).split("."))


def load_card(client, repo: str, version: str, create: bool) -> tuple[dict, dict] | None:
    title = f"Release {version}"
    issue = client.find_issue_by_title(repo, title)
    if not issue:
        if not create:
            print(f"No {title} issue yet; nothing to update.", file=sys.stderr)
            return None
        issue = client.create_issue(repo, title, "Release card.")
    current = client.get_issue(repo, issue["number"])
    return issue, parse_state(current.get("body", ""), version)


def save(client, repo: str, issue: dict, state: dict) -> str:
    client.edit_body(repo, issue["number"], render_body(state, repo))
    column, headline = target_status(state)
    client.move(repo, issue["number"], column)
    if column == "Done":
        if issue.get("state") != "CLOSED":
            client.unpin_if_pinned(repo, issue["number"])
            client.comment(repo, issue["number"], f"Closed: {headline}.")
            client.close_issue(repo, issue["number"])
    elif issue.get("state") == "CLOSED":
        client.reopen_issue(repo, issue["number"])
    print(f"Release {state['version']}: {column} ({headline})")
    return column


def supersede_older(client, repo: str, version: str) -> list[int]:
    done = []
    for old in client.open_release_issues(repo):
        old_version = RELEASE_TITLE.match(old["title"]).group(1)
        if version_tuple(old_version) >= version_tuple(version):
            continue
        state = parse_state(client.get_issue(repo, old["number"]).get("body", ""), old_version)
        if state["deploy"] == "deployed" or state["superseded_by"]:
            continue
        state["superseded_by"] = version
        save(client, repo, old, state)
        done.append(old["number"])
    return done


def run(client, repo: str, args) -> int:
    version, _ = rs.normalize_version(args.version)
    if args.command == "start":
        issue, state = load_card(client, repo, version, create=True)
        state["superseded_by"] = ""
        save(client, repo, issue, state)
        supersede_older(client, repo, version)
        return 0
    loaded = load_card(client, repo, version, create=True)
    issue, state = loaded
    if args.command == "step":
        state["steps"][args.step] = {"state": RESULT_STATE[args.result], "url": args.run_url}
    else:
        state["deploy"] = {"started": "deploying", "success": "deployed", "website-pending": "website-pending", "failure": "failed", "cancelled": "cancelled"}[args.result]
        state["deploy_url"] = args.run_url
    save(client, repo, issue, state)
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = ap.add_subparsers(dest="command", required=True)
    for name in ("start", "step", "deploy"):
        p = sub.add_parser(name)
        p.add_argument("--version", required=True)
        p.add_argument("--run-url", default="")
        p.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY", "rzvdaniel/automaton"))
        p.add_argument("--board", default=os.environ.get("AGENT_BOARD", "rzvdaniel/17"))
        if name == "step":
            p.add_argument("--step", required=True, choices=list(STEPS))
        if name != "start":
            p.add_argument("--result", required=True, choices=(["success", "failure", "cancelled"] if name == "step" else ["started", "success", "website-pending", "failure", "cancelled"]))
    args = ap.parse_args(argv)
    client = CardClient(os.environ.get("AGENT_GH", "gh"), args.board, os.path.join(HERE, "agent-board.sh"))
    return run(client, args.repo, args)


if __name__ == "__main__":
    sys.exit(main())
