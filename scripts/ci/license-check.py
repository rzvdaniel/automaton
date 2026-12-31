#!/usr/bin/env python3
"""Fail when a package we use has a license that is not on our list (#2930).

  license-check.py npm <folder with package-lock.json>...
  license-check.py nuget <folder with restored projects>    (run `dotnet restore` first)

Checks every package, also the ones our packages bring in. A missing or unclear license fails too: primeicons 8 and
PrimeVue 5 went commercial and only say "SEE LICENSE IN LICENSE.md". Adding a license or an exception here is the
owner's decision, never part of a package update.
"""
import concurrent.futures
import glob
import hashlib
import json
import os
import re
import sys
import urllib.request
import xml.etree.ElementTree as ET

ALLOWED = {"MIT", "MIT-0", "ISC", "Apache-2.0", "BSD-2-Clause", "BSD-3-Clause", "0BSD", "BlueOak-1.0.0", "CC0-1.0",
           "CC-BY-4.0", "OFL-1.1", "MPL-2.0", "Python-2.0", "PostgreSQL"}

# NuGet packages without a license name: the text of their license file (years ignored), or their license address.
# A changed text fails, so someone reads it again.
ALLOWED_TEXTS = {
    "d53ea3ac07bdae43": "Hangfire: LGPL v3 or commercial, we use it under LGPL v3",
    "a39e9fa8bda96f0c": "Hangfire.PostgreSql: LGPL v3",
    "67b33f45bdc82e5a": "Microsoft.Data.SqlClient.SNI: Microsoft terms, free to use and ship",
    "adf031fe6e62a9eb": "Microsoft.Identity.Client.NativeInterop: Microsoft terms, free to use and ship",
    "dcf6998d360186b8": "NUnit: MIT",
    "fe2a9817987f862e": "NUnit.Analyzers: MIT",
}
ALLOWED_URLS = {
    "https://www.apache.org/licenses/LICENSE-2.0.html": "Apache-2.0",
    "https://github.com/dotnet/corefx/blob/master/LICENSE.TXT": "MIT",
    "https://github.com/dotnet/standard/blob/master/LICENSE.TXT": "MIT",
    "https://github.com/darrenkopp/murmurhash-net/blob/master/LICENSE.md": "Apache-2.0",
    "http://go.microsoft.com/fwlink/?LinkId=329770": "Microsoft .NET library terms, free to use and ship",
}


def allowed(expression):
    """True for a license name on the list. OR needs one of them, AND needs all."""
    text = str(expression or "").strip()
    while text.startswith("(") and text.endswith(")") and "(" not in text[1:-1]:
        text = text[1:-1].strip()
    if "(" in text:
        return False
    return any(all(part.strip() in ALLOWED for part in re.split(r"\s+AND\s+", option))
               for option in re.split(r"\s+OR\s+", text))


def fetch(url):
    for attempt in range(3):
        try:
            with urllib.request.urlopen(url, timeout=20) as answer:
                return json.load(answer)
        except OSError:
            if attempt == 2:
                raise


def npm_license(entry):
    """The license in package metadata, which older packages write as an object or a list."""
    value = entry.get("license") or entry.get("licenses")
    if isinstance(value, list):
        return " OR ".join(npm_license({"license": item}) for item in value)
    return (value.get("type") or "") if isinstance(value, dict) else (value or "")


def npm_problems(lock, get=fetch):
    packages = {}
    for path, entry in lock["packages"].items():
        if path and not entry.get("link") and entry.get("version"):
            name = entry.get("name") or path.split("node_modules/")[-1]
            packages[name, entry["version"]] = npm_license(entry)
    # Lock files leave the license out for some packages: ask the registry.
    unknown = [key for key, value in packages.items() if not value]
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        found = pool.map(lambda key: npm_license(get(f"https://registry.npmjs.org/{key[0].replace('/', '%2f')}/{key[1]}")), unknown)
        packages.update(zip(unknown, found))
    return len(packages), [f"{name} {version}: {value or 'no license'}"
                           for (name, version), value in sorted(packages.items()) if not allowed(value)]


def text_hash(text):
    return hashlib.sha256(" ".join(re.sub(r"\b20\d\d\b", "", text).split()).encode()).hexdigest()[:16]


def nuget_problem(folder):
    """Why this unpacked package is not allowed, or None."""
    specs = glob.glob(os.path.join(glob.escape(folder), "*.nuspec"))
    if not specs:
        return "package not found, run dotnet restore first"
    values = {e.tag.split("}")[-1]: e for e in ET.parse(specs[0]).getroot().iter()}
    license_, url = values.get("license"), values.get("licenseUrl")
    if license_ is not None and license_.get("type") == "expression":
        return None if allowed(license_.text) else license_.text
    if license_ is not None:
        path = os.path.join(folder, *re.split(r"[\\/]", (license_.text or "").strip()))
        if not os.path.isfile(path):
            return f"license file {license_.text} not found"
        with open(path, encoding="utf-8-sig", errors="replace") as file:
            found = text_hash(file.read())
        return None if found in ALLOWED_TEXTS else f"unknown license text in {license_.text} ({found})"
    address = (url.text or "").strip() if url is not None else ""
    return None if address in ALLOWED_URLS else address or "no license"


def nuget_problems(root):
    folders = {}
    for path in glob.glob(os.path.join(root, "**", "obj", "project.assets.json"), recursive=True):
        with open(path, encoding="utf-8") as file:
            assets = json.load(file)
        for name, library in assets["libraries"].items():
            if library["type"] == "package":
                options = [os.path.join(base, library["path"]) for base in assets["packageFolders"]]
                folders[name] = next((o for o in options if os.path.isdir(o)), options[0])
    problems = [(name, nuget_problem(folder)) for name, folder in sorted(folders.items())]
    return len(folders), [f"{name.replace('/', ' ')}: {problem}" for name, problem in problems if problem]


def main(args):
    if len(args) < 2 or args[0] not in ("npm", "nuget"):
        sys.exit(__doc__)
    failed = False
    for folder in args[1:]:
        if args[0] == "npm":
            with open(os.path.join(folder, "package-lock.json"), encoding="utf-8") as file:
                count, problems = npm_problems(json.load(file))
        else:
            count, problems = nuget_problems(folder)
        if not count:
            problems = ["no packages found"]
        for problem in problems:
            print(f"::error::{folder}: {problem}")
        print(f"{folder}: {count} packages checked, {len(problems)} problems.")
        failed = failed or bool(problems)
    if failed:
        print("See docs/maintainers/dependency-audit.md. Do not extend the list without the owner's approval.")
    return failed


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
