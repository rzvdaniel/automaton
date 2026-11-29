#!/usr/bin/env python3
"""Unit tests for scripts/ci/scan-report.py allowlist matching."""
import importlib.util
import json
import pathlib
import subprocess
import sys
import tempfile
import unittest

CI_DIR = pathlib.Path(__file__).resolve().parent
SCAN_REPORT = CI_DIR / "scan-report.py"
ALLOWLIST = CI_DIR / "scan-allowlist.txt"

spec = importlib.util.spec_from_file_location("scan_report", SCAN_REPORT)
scan_report = importlib.util.module_from_spec(spec)
spec.loader.exec_module(scan_report)


def _zap_report(instances):
    return {
        "site": [
            {
                "@name": "https://api.example.test",
                "alerts": [
                    {
                        "pluginid": "40018",
                        "alert": "SQL Injection",
                        "riskcode": "3",
                        "instances": instances,
                    }
                ],
            }
        ]
    }


class ScanReportAllowlistTests(unittest.TestCase):
    def setUp(self):
        self.rules = scan_report.load_allowlist(str(ALLOWLIST))

    def test_exact_endpoint_and_param_allowed(self):
        self.assertTrue(
            scan_report.allowed(
                self.rules,
                "40018",
                "https://api.example.test/api/AiChatHistory/sessions/active?resourceType=General&resourceId=resourceId&provider=provider' AND '1'='1' -- &model=model",
                "provider",
            )
        )
        self.assertTrue(
            scan_report.allowed(
                self.rules,
                "40018",
                "https://api.example.test/api/AiChatHistory/sessions/active?resourceType=General AND 1=1 -- &resourceId=resourceId",
                "resourceType",
            )
        )
        self.assertTrue(scan_report.allowed(self.rules, "40018", "https://api.example.test/api/ClientLogs", ""))
        self.assertTrue(scan_report.allowed(self.rules, "40018", "https://api.example.test/api/Projects", "name"))
        self.assertTrue(scan_report.allowed(self.rules, "40018", "https://api.example.test/api/Projects?name=a", "name"))
        self.assertTrue(scan_report.allowed(self.rules, "40018", "https://api.example.test/api/Token/RefreshAccessToken", ""))

    def test_subpaths_and_other_params_rejected(self):
        self.assertFalse(
            scan_report.allowed(
                self.rules,
                "40018",
                "https://api.example.test/api/Projects/00000000-0000-0000-0000-000000000001/reactivate",
                "",
            )
        )
        self.assertFalse(
            scan_report.allowed(
                self.rules,
                "40018",
                "https://api.example.test/api/AiChatHistory/sessions/active/x",
                "provider",
            )
        )
        self.assertFalse(
            scan_report.allowed(
                self.rules,
                "40018",
                "https://api.example.test/api/AiChatHistory/sessions/active?resourceType=General&model=m",
                "model",
            )
        )
        self.assertFalse(
            scan_report.allowed(
                self.rules,
                "40018",
                "https://api.example.test/api/SomeOtherEndpoint",
                "",
            )
        )

    def test_wildcard_and_non_path_substring_still_work(self):
        rules = [("10038", "*"), ("9999/tcp", "host")]
        self.assertTrue(scan_report.allowed(rules, "10038", "https://api.example.test/anything"))
        self.assertTrue(scan_report.allowed(rules, "9999/tcp", "host"))
        self.assertFalse(scan_report.allowed(rules, "9999/tcp", "other"))

    def test_cli_end_to_end_allowlisted_and_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            ok_path = pathlib.Path(tmp) / "ok.json"
            ok_path.write_text(
                json.dumps(
                    _zap_report(
                        [
                            {
                                "uri": "https://api.example.test/api/AiChatHistory/sessions/active?resourceType=General&resourceId=resourceId&provider=provider' AND '1'='1' -- &model=model",
                                "param": "provider",
                            },
                            {
                                "uri": "https://api.example.test/api/AiChatHistory/sessions/active?resourceType=General AND 1=1 -- &resourceId=resourceId",
                                "param": "resourceType",
                            },
                            {"uri": "https://api.example.test/api/ClientLogs", "param": ""},
                            {"uri": "https://api.example.test/api/Projects", "param": ""},
                            {"uri": "https://api.example.test/api/Token/RefreshAccessToken", "param": ""},
                        ]
                    )
                ),
                encoding="utf-8",
            )
            res = subprocess.run(
                [sys.executable, str(SCAN_REPORT), "--allowlist", str(ALLOWLIST), "--zap", f"api-spec={ok_path}"],
                capture_output=True,
                text=True,
            )
            self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
            self.assertIn("0 finding(s) fail the check.", res.stdout)

            fail_path = pathlib.Path(tmp) / "fail.json"
            fail_path.write_text(
                json.dumps(
                    _zap_report(
                        [
                            {
                                "uri": "https://api.example.test/api/Projects/00000000-0000-0000-0000-000000000001/reactivate",
                                "param": "",
                            },
                            {
                                "uri": "https://api.example.test/api/AiChatHistory/sessions/active/x",
                                "param": "provider",
                            },
                            {
                                "uri": "https://api.example.test/api/AiChatHistory/sessions/active?resourceType=General&model=m",
                                "param": "model",
                            },
                        ]
                    )
                ),
                encoding="utf-8",
            )
            res_fail = subprocess.run(
                [sys.executable, str(SCAN_REPORT), "--allowlist", str(ALLOWLIST), "--zap", f"api-spec={fail_path}"],
                capture_output=True,
                text=True,
            )
            self.assertEqual(res_fail.returncode, 1, res_fail.stdout + res_fail.stderr)
            self.assertIn("3 finding(s) fail the check.", res_fail.stdout)


if __name__ == "__main__":
    unittest.main()
