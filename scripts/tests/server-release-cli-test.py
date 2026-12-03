#!/usr/bin/env python3
"""server-release.yml publishes the CLI binaries in the release itself (#2131)."""
import pathlib, re, subprocess, sys, tempfile

repo = pathlib.Path(__file__).resolve().parents[2]
text = (repo / ".github/workflows/server-release.yml").read_text()


def job(name):
    m = re.search(r"^  %s:\n(.*?)(?=^  [a-z][a-z-]*:\n|\Z)" % re.escape(name), text, re.S | re.M)
    assert m, f"job {name} missing"
    return m.group(1)


def needs(name):
    m = re.search(r"^    needs: (\[[^\]]*\]|\S+)", job(name), re.M)
    return set(re.findall(r"[a-z-]+", m.group(1))) if m else set()


def fail(msg):
    print("FAIL:", msg)
    sys.exit(1)


promote = job("promote")
if "cli-binaries" in text.replace("cli-binaries.yml", ""):
    fail("the post-release cli-binaries job must be gone")
if "cli-build" not in needs("promote") or "needs.cli-build.result == 'success'" not in promote:
    fail("promote must require the CLI build")
if "cli-build" not in needs("install-check") or "cli-build" not in needs("publish"):
    fail("install-check and publish must wait for the CLI build")
if "collect-cli-assets.sh cli-dist" not in promote:
    fail("promote must collect the CLI files")
create = re.search(r"gh release create[^\n]*", promote).group(0)
if '"${cli_assets[@]}"' not in create:
    fail("gh release create must carry the CLI files")
# Every job after promote must not be skipped only because install-check was.
for name in re.findall(r"^  ([a-z][a-z-]*):\n", text, re.M):
    if "promote" in needs(name):
        m = re.search(r"^    if: (.*)$", job(name), re.M)
        if not m or "always()" not in m.group(1) and "!cancelled()" not in m.group(1):
            fail(f"{name} runs after promote and needs always() or !cancelled()")
# Missing file test.
script = repo / "scripts/ci/collect-cli-assets.sh"
names = ["automaton-linux-x64", "automaton-linux-arm64", "automaton-osx-arm64", "automaton-osx-x64", "automaton-win-x64.exe"]
with tempfile.TemporaryDirectory() as d:
    d = pathlib.Path(d)
    for n in names:
        (d / n).write_text("b"); (d / (n + ".sha256")).write_text("s")
    r = subprocess.run(["bash", str(script), str(d)], capture_output=True, text=True)
    if r.returncode != 0 or len(r.stdout.split()) != 10:
        fail("complete set must list ten files: " + r.stderr)
    for victim in (names[2], names[4] + ".sha256"):
        (d / victim).unlink()
        r = subprocess.run(["bash", str(script), str(d)], capture_output=True, text=True)
        if r.returncode == 0 or victim not in r.stderr:
            fail(f"missing {victim} must fail")
        (d / victim).write_text("x")
print("ok")
