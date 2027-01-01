#!/usr/bin/env python3
"""Helpers of .github/workflows/review-pr.yml (#2128).

review-pr.py previous <owner/repo> <pr> <main|security> <commit> <file>
    Prints issue_url= (the issue the pull request names) for GITHUB_OUTPUT. When there is an earlier review record of that
    kind, writes the latest to <file> and prints previous_file= and previous_commit=. The findings come from GitHub, never from whoever asked for the review.
review-pr.py check <result.json>
    Exits 0 when the reviewer's result is valid, 1 when it is missing or malformed.
"""
import json
import runpy
import sys
from pathlib import Path

gate = runpy.run_path(str(Path(__file__).with_name("merge-gate.py")))


def previous(reviews: list[dict], author: str, kind: str, commit: str) -> tuple[str, str] | None:
    """(commit, text) of the latest record of this kind on another commit."""
    found = []
    for review in reviews:
        record = gate["read_record"](review, author)
        if record and record["kind"] == kind and record["commit"] != commit:
            found.append((record["at"], record["commit"], review["body"]))
    return max(found)[1:] if found else None


def main(args: list[str]) -> int:
    if len(args) == 6 and args[0] == "previous":
        _, repo, number, kind, commit, target = args
        pr = json.loads(gate["gh"]("pr", "view", number, "--repo", repo, "--json", "author,body"))
        issues = gate["CLOSING_NUM"].findall(pr["body"] or "") + gate["issue_refs"](pr["body"] or "")
        print(f"issue_url=https://github.com/{repo}/issues/{issues[0]}" if issues else "issue_url=")
        earlier = previous(gate["fetch_reviews"](int(number), repo), pr["author"]["login"], kind, commit)
        if earlier:
            Path(target).write_text(earlier[1], encoding="utf-8")
            print(f"previous_file={target}\nprevious_commit={earlier[0]}")
        return 0
    if len(args) == 2 and args[0] == "check":
        path = Path(args[1])
        return 0 if path.is_file() and gate["parse_result"](path.read_text(encoding="utf-8")) else 1
    print(__doc__)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
