#!/usr/bin/env python3
"""Tests for scripts/ci/license-check.py (#2930). No network."""
import importlib.util
import json
import os
import tempfile
import unittest

path = os.path.join(os.path.dirname(__file__), "..", "ci", "license-check.py")
spec = importlib.util.spec_from_file_location("license_check", path)
check = importlib.util.module_from_spec(spec)
spec.loader.exec_module(check)


def lock(name, version="1.0.0", **entry):
    return {"packages": {"": {"name": "root"}, f"node_modules/{name}": {"version": version, **entry}}}


def package(folder, metadata, files=()):
    os.makedirs(folder)
    with open(os.path.join(folder, "a.nuspec"), "w", encoding="utf-8") as file:
        file.write(f'<package xmlns="http://schemas.microsoft.com/x"><metadata><id>A</id>{metadata}</metadata></package>')
    for name, text in files:
        with open(os.path.join(folder, name), "w", encoding="utf-8") as file:
            file.write(text)


class Names(unittest.TestCase):
    def test_or_needs_one_and_needs_all(self):
        for text, expected in [("MIT", True), ("(MIT OR GPL-3.0)", True), ("GPL-3.0 OR AGPL-3.0", False),
                               ("MIT AND Apache-2.0", True), ("MIT AND Commercial", False),
                               ("(MIT OR X) AND Y", False), ("", False), (None, False), ("UNLICENSED", False)]:
            self.assertEqual(check.allowed(text), expected, text)


class Npm(unittest.TestCase):
    def problems(self, data, answer=None):
        def get(url):
            if answer is None:
                self.fail(f"asked the registry: {url}")
            return answer
        return check.npm_problems(data, get)[1]

    def test_allowed_passes_without_the_registry(self):
        self.assertEqual(self.problems(lock("vue", license="MIT")), [])

    def test_packages_that_went_commercial_fail(self):
        for name, version in [("primeicons", "8.0.2"), ("primevue", "5.0.6")]:
            self.assertEqual(self.problems(lock(name, version, license="SEE LICENSE IN LICENSE.md")),
                             [f"{name} {version}: SEE LICENSE IN LICENSE.md"])

    def test_missing_license_is_read_from_the_registry(self):
        self.assertEqual(self.problems(lock("@a/b"), {"license": "ISC"}), [])
        self.assertEqual(self.problems(lock("a"), {"licenses": [{"type": "MIT"}, {"type": "GPL"}]}), [])
        self.assertEqual(self.problems(lock("a"), {"license": "Commercial"}), ["a 1.0.0: Commercial"])
        self.assertEqual(self.problems(lock("a"), {}), ["a 1.0.0: no license"])

    def test_entry_without_a_version_is_checked(self):
        self.assertEqual(self.problems({"packages": {"node_modules/a": {"license": "Commercial"}}}), ["a : Commercial"])


class NuGet(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = temp.name

    def problem(self, metadata, files=()):
        folder = os.path.join(self.root, str(len(os.listdir(self.root))))
        package(folder, metadata, files)
        return check.nuget_problem(folder)

    def test_license_names(self):
        self.assertIsNone(self.problem('<license type="expression">Apache-2.0 OR MPL-2.0</license>'))
        self.assertEqual(self.problem('<license type="expression">RPL-1.5</license>'), "RPL-1.5")

    def test_license_files(self):
        metadata = '<license type="file">LICENSE.md</license><licenseUrl>https://aka.ms/deprecateLicenseUrl</licenseUrl>'
        self.assertIn("unknown license text in LICENSE.md", self.problem(metadata, [("LICENSE.md", "Pay us. 2026")]))
        self.assertIn("not found", self.problem(metadata))
        check.ALLOWED_TEXTS[check.text_hash("Free. (c) 2013-2025 A")] = "test"
        self.assertIsNone(self.problem(metadata, [("LICENSE.md", "Free. (c) 2013-2026\n A")]))

    def test_license_addresses(self):
        self.assertIsNone(self.problem("<licenseUrl>https://www.apache.org/licenses/LICENSE-2.0.html</licenseUrl>"))
        self.assertEqual(self.problem("<licenseUrl>https://example.com/eula</licenseUrl>"), "https://example.com/eula")
        self.assertEqual(self.problem(""), "no license")

    def test_reads_restored_projects(self):
        package(os.path.join(self.root, "cache", "a", "1.0.0"), '<license type="expression">Paid</license>')
        project = os.path.join(self.root, "src", "P", "obj")
        os.makedirs(project)
        with open(os.path.join(project, "project.assets.json"), "w", encoding="utf-8") as file:
            json.dump({"packageFolders": {os.path.join(self.root, "cache"): {}},
                       "libraries": {"A/1.0.0": {"type": "package", "path": "a/1.0.0"}, "Q/1.0.0": {"type": "project"}}}, file)
        self.assertEqual(check.nuget_problems(os.path.join(self.root, "src")), (1, ["A 1.0.0: Paid"]))

    def test_nothing_restored_fails(self):
        self.assertTrue(check.main(["nuget", self.root]))


if __name__ == "__main__":
    unittest.main()
