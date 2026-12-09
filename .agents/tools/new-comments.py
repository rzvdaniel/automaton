#!/usr/bin/env python3
import os, re, subprocess, sys
from pathlib import Path

LIMIT = 3
TRIPLE_D = chr(34) * 3
TRIPLE_S = chr(39) * 3
SLASH = {".cs", ".ts", ".tsx", ".js", ".mjs", ".vue"}
HASH = {".py", ".sh", ".bash"}
GENERATED = re.compile(r"(^|/)(Migrations|node_modules|dist|bin|obj)/|\.(g|Designer)\.cs$|\.min\.js$|\.d\.ts$")
SLASH_START = ("//", "/*", "*", "<!--", "-->")
JUSTIFIED = re.compile(r"^\s*Comments:\s*\S", re.M | re.I)


def comment_lines(path, added):
    ext = Path(path).suffix.lower()
    if GENERATED.search(path) or (ext not in SLASH and ext not in HASH):
        return 0
    count, in_doc = 0, False
    for line in added:
        s = line.strip()
        if ext in HASH:
            if s.startswith("#!"):
                continue
            if ext == ".py" and s.count(TRIPLE_D) % 2 == 1:
                in_doc = not in_doc
                count += 1
            elif in_doc or s.startswith("#") or (ext == ".py" and s.startswith((TRIPLE_D, TRIPLE_S))):
                count += 1
        elif s.startswith(SLASH_START):
            count += 1
    return count


def added_by_file(diff):
    files, current = {}, None
    for line in diff.splitlines():
        if line.startswith("+++ "):
            name = line[4:]
            current = name[2:] if name.startswith("b/") else None
            if current:
                files[current] = []
        elif current and line.startswith("+"):
            files[current].append(line[1:])
    return files


def count(diff):
    return sum(comment_lines(p, a) for p, a in added_by_file(diff).items())


def check(diff, body):
    n = count(diff)
    if n <= LIMIT or JUSTIFIED.search(body or ""):
        return 0, f"{n} comment lines added; ok"
    return 1, f"{n} comment lines added (limit {LIMIT}). Remove comments that restate the code, or add a line 'Comments: <why>' to the PR description."


def live_body(pr, run=subprocess.run):
    r = run(["gh", "pr", "view", str(pr), "--json", "body", "--jq", ".body"], capture_output=True, text=True)
    if r.returncode != 0:
        raise RuntimeError(f"could not read the description of PR {pr}: {(r.stderr or '').strip()}")
    return r.stdout


def main():
    base = sys.argv[1] if len(sys.argv) > 1 else os.environ.get("BASE_SHA", "origin/main")
    head = sys.argv[2] if len(sys.argv) > 2 else os.environ.get("HEAD_SHA", "HEAD")
    diff = subprocess.run(["git", "diff", "-U0", f"{base}...{head}"], capture_output=True, text=True, check=True).stdout
    pr = os.environ.get("PR_NUMBER")
    try:
        body = live_body(pr) if pr else os.environ.get("PR_BODY", "")
    except RuntimeError as e:
        print(e)
        return 1
    code, msg = check(diff, body)
    print(msg)
    return code


if __name__ == "__main__":
    sys.exit(main())
