#!/usr/bin/env python3
"""The release checks read the code from the links the API writes now and from those of older releases."""
import pathlib
import re
import subprocess
import sys
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]


def code_of(link):
    return subprocess.run([sys.executable, "-I", ROOT / "scripts/ci/link-code.py", link],
                          check=True, capture_output=True, text=True).stdout.strip()


class LinkCodeTest(unittest.TestCase):
    def test_the_link_the_api_writes_now(self):
        source = (ROOT / "src/Automaton.Api/Services/AdminUserProvisioningService.cs").read_text(encoding="utf-8")
        written = re.search(r'/reset-password[^"]*code=\{code\}[^"]*', source)
        self.assertIsNotNone(written, "the API builds the link in another way; update link-code.py and this test")
        link = "https://studio.example.com" + re.sub(r"\{[^}]*\}", "a%2Bb%40example.com", written[0].replace("{code}", "Q0-_x"))
        self.assertEqual(code_of(link), "Q0-_x")

    def test_the_link_of_an_older_release(self):
        self.assertEqual(code_of("https://studio.example.com/reset-password?email=a%40b.com&code=Q0-_x&create=true"), "Q0-_x")

    def test_no_code(self):
        self.assertEqual(code_of("https://studio.example.com/reset-password"), "")
        self.assertEqual(code_of(""), "")


if __name__ == "__main__":
    unittest.main()
