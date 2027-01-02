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
if re.search(r"^  cli-binaries:", text, re.M):
    fail("the post-release cli-binaries job must be gone")
build = job("cli-build")
for rid in ("linux-x64", "linux-arm64", "osx-arm64", "osx-x64", "win-x64"):
    if f"rid: {rid}" not in build:
        fail(f"cli-build must build {rid}")
if "macos" in text:
    fail("no release job may wait for a Mac machine; mac-cli-test.yml runs the Mac files afterwards")
mac = (repo / ".github/workflows/mac-cli-test.yml").read_text()
if "mac-signature.py" not in build or "workflows: [Release]" not in mac or any(f"rid: {rid}" not in mac for rid in ("osx-arm64", "osx-x64")):
    fail("the release must check that the Mac files are signed, and mac-cli-test.yml must run them")
if "gh release view" in re.sub(r"#.*", "", mac) or "gh release list" not in mac or "isPrerelease" in mac or "conclusion" in mac:
    fail("mac-cli-test.yml must run the newest release, also when it is a pre-release or a later release step failed")
if ".sha256" not in build or "--version" not in build:
    fail("cli-build must smoke test and write checksums")
if "cli-build" not in needs("promote") or "needs.cli-build.result == 'success'" not in promote:
    fail("promote must require the CLI build")
if "cli-build" not in needs("install-check"):
    fail("install-check must wait for the CLI build")
if "bundle-checks" in needs("install-check") or "bundle-checks" not in needs("publish") or "needs.bundle-checks.result == 'success'" not in job("publish"):
    fail("publish must require the bundle tests, and the install check must not wait for them")
parts = re.search(r"^        part: \[(.*)\]", job("bundle-checks"), re.M).group(1).split(", ")
if sorted(parts) != ["install", "restore"] or sorted(re.findall(r"if: matrix\.part == '(\w+)'", job("bundle-checks"))) != sorted(parts):
    fail("bundle-checks must run both its install part and its restore part")
if re.search(r"\| head[^|\n]*\)$", job("report"), re.M):
    fail("head closes the pipe early, and pipefail then loses the report")
create = re.search(r"gh release create[^\n]*", promote).group(0)
if "cli-dist/*" not in create or "pattern: cli-*" not in promote:
    fail("gh release create must carry every CLI file (binaries and .sha256)")
# Every job after promote must not be skipped only because install-check was.
for name in re.findall(r"^  ([a-z][a-z-]*):\n", text, re.M):
    if "promote" in needs(name):
        m = re.search(r"^    if: (.*)$", job(name), re.M)
        if not m or "always()" not in m.group(1) and "!cancelled()" not in m.group(1):
            fail(f"{name} runs after promote and needs always() or !cancelled()")
print("ok")
