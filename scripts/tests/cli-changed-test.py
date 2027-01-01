#!/usr/bin/env python3
"""cli-changed.py compares with the CLI that is on NuGet, not with the previous server tag."""
import json, pathlib, subprocess, sys, tempfile

repo = pathlib.Path(__file__).resolve().parents[2]
script = repo / "scripts/ci/cli-changed.py"

with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder:
    work, feed = pathlib.Path(folder, "git"), pathlib.Path(folder, "feed")
    work.mkdir(), feed.mkdir()

    def git(*args):
        return subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.test", *args], cwd=work, check=True, capture_output=True, text=True).stdout.strip()

    def commit(path):
        file = work / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(file.read_text() + "x" if file.exists() else "x")
        git("add", "."), git("commit", "-qm", path)
        return git("rev-parse", "HEAD")

    def publish(**built):
        (feed / "index.json").write_text(json.dumps({"versions": [v.strip("_").replace("_", ".") for v in built]}))
        for version, sha in built.items():
            target = feed / version.strip("_").replace("_", ".")
            target.mkdir(exist_ok=True)
            (target / "automaton.cli.nuspec").write_text(f'<package><metadata><repository type="git" commit="{sha}" /></metadata></package>' if sha else "<package/>")

    def check(name, at, expected, text):
        done = subprocess.run([sys.executable, str(script), at, feed.as_uri()], cwd=work, capture_output=True, text=True)
        if done.returncode != expected or text not in done.stdout:
            sys.exit(f"FAIL: {name}: exit {done.returncode}, expected {expected}\n{done.stdout}{done.stderr}")

    git("init", "-q")
    first = commit("src/Automaton.Cli/a.cs")
    changed = commit("src/Automaton.Core/b.cs")
    git("tag", "server-v0.0.2")  # its checks failed, so it published no CLI
    release = commit("docs/c.md")

    publish(_1_0_20261230_6=first)
    check("a change that only a failed release holds", release, 0, "changed since CLI 1.0.20261230.6")
    publish(_1_0_20261230_9=first, _1_0_20261230_10=changed)
    check("no change since the newest CLI", release, 3, "unchanged since CLI 1.0.20261230.10")
    publish(_1_0_20261230_6="0" * 40)
    check("a commit this repository does not hold", release, 0, "not in this repository")
    publish(_1_0_20261230_6="")
    check("a package without a commit", release, 0, "does not say")
    publish()
    check("no package yet", release, 0, "No CLI")

workflow = (repo / ".github/workflows/server-release.yml").read_text(encoding="utf-8")
if "python3 scripts/ci/cli-changed.py" not in workflow:
    sys.exit("FAIL: server-release.yml must ask cli-changed.py")
print("ok")
