#!/usr/bin/env python3
"""Move a card whose release check failed to Inbox and say that a person decides the next round (#2797)."""
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
BOARD = os.path.join(HERE, "agent-board.sh")


def comment_body(repo, number):
    return (
        "The release check failed. Moved to Inbox, it needs the owner: nothing starts by itself. "
        f"The findings are in the check's comments above: https://github.com/{repo}/issues/{number}"
    )


def run(args):
    subprocess.run(args, check=True)


def return_card(repo, number, board=BOARD, runner=run):
    runner(["bash", board, "move", repo, str(number), "Inbox", "--add"])
    runner(["gh", "issue", "comment", str(number), "--repo", repo, "--body", comment_body(repo, number)])


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: return-failed-verification.py <owner/repo> <issue number>")
    return_card(sys.argv[1], sys.argv[2])
