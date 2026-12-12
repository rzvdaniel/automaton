#!/usr/bin/env python3
"""Return a card whose release check failed to Ready for agents and say a next round starts (#2466)."""
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
BOARD = os.path.join(HERE, "agent-board.sh")


def comment_body(repo, number):
    return (
        "Next round: the release check failed, so this card is back in Ready for agents. "
        f"The findings are in the check's comments above: https://github.com/{repo}/issues/{number}"
    )


def run(args):
    subprocess.run(args, check=True)


def return_card(repo, number, board=BOARD, runner=run):
    runner(["bash", board, "move", repo, str(number), "Ready for agents"])
    runner(["gh", "issue", "comment", str(number), "--repo", repo, "--body", comment_body(repo, number)])


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: return-failed-verification.py <owner/repo> <issue number>")
    return_card(sys.argv[1], sys.argv[2])
