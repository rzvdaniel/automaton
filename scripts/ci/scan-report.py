#!/usr/bin/env python3
"""Turns ZAP baseline JSON reports and an nmap grepable report into a Markdown summary and an exit code.

  scan-report.py --allowlist FILE [--zap NAME=report.json ...] [--nmap nmap.gnmap] [--warn-rule ID ...] [--summary out.md]

Exit 1 when a finding is not allowlisted and is high, a missing security header, or an unexpected open port.
Allowlist lines: `<zap plugin id[:METHOD] | port/tcp> <[host label:]/path[?param], host, or *> <reason>`; blank lines and `#` lines are ignored,
and a line without a reason is an error. In a path, `*` is any one segment and `{id}` is the literal `id` ZAP sends, alone or with a payload appended.
"""
import argparse
import json
import re
import subprocess
import sys
from collections import Counter
from urllib.parse import urlsplit

HEADER_RULES = {"10038", "10020", "10035", "10021", "10037"}  # CSP, clickjacking, HSTS, nosniff, server version leak
EXPECTED_PORTS = {22, 80, 443, 5671}  # 5671: Runner broker (amqps), documented as required
API_FAIL_RULES = {"90022"}  # Application Error Disclosure (stack trace): fails in the signed-in API scan (a report named api-*)


def load_allowlist(path):
    rules = []
    for n, line in enumerate(open(path, encoding="utf-8"), 1):
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        parts = line.split(None, 2)
        if len(parts) < 3:
            sys.exit(f"{path}:{n}: needs '<id> <url substring or *> <reason>'")
        rules.append((parts[0], parts[1]))
    return rules


def segment_matches(want, got):
    if want == "{id}":
        return re.fullmatch(r"id([+%].*)?", got) is not None
    return want == got or (want == "*" and bool(got))


def path_matches(pattern, path):
    want, got = pattern.split("/"), path.split("/")
    return len(want) == len(got) and all(map(segment_matches, want, got))


def where_matches(pattern, where, param):
    parts = urlsplit(where) if "://" in where else None
    host, colon, path = pattern.partition(":/")
    if colon and not host.startswith("/"):
        if not parts or host != (parts.hostname or "").split(".")[0]:
            return False
        pattern = "/" + path
    if not pattern.startswith("/"):
        return pattern in ("*", where)
    pattern, has_param, want_param = pattern.partition("?")
    if has_param and param != want_param:
        return False
    return path_matches(pattern, parts.path if parts else where)


def allowed(rules, key, where, param="", method=""):
    for rule, pattern in rules:
        rule_key, has_method, rule_method = rule.partition(":")
        if rule_key == key and (not has_method or rule_method == method) and where_matches(pattern, where, param):
            return True
    return False


ATTACKS = {}
REPEAT_RULES = {"40018"}  # SQL injection: a hit that does not repeat is reported, not failing (#2442)


def repeated(recheck, pid, where, param, method):
    attack, evidence = ATTACKS.get((pid, where, param, method), ("", ""))
    return subprocess.run([*recheck, where, method or "GET", param, attack, evidence], check=False).returncode == 0


def zap_findings(name, path, skip_site=None):
    findings = []
    data = json.load(open(path, encoding="utf-8"))
    for site in data.get("site", []):
        if skip_site and skip_site in site.get("@host", site.get("@name", "")):
            continue
        for a in site.get("alerts", []):
            risk = int(a.get("riskcode", 0))
            pid = str(a.get("pluginid"))
            api_fail = name.startswith("api-") and pid in API_FAIL_RULES
            if risk < 2 and pid not in HEADER_RULES and not api_fail:
                continue
            instances = [(i.get("uri", ""), i.get("param", ""), i.get("evidence", ""), i.get("method", "")) for i in a.get("instances", [])] or [(site.get("@name", name), "", "", "")]
            level = "high" if risk >= 3 else "fail" if pid in HEADER_RULES or api_fail else "medium"
            for uri, param, ev, method in instances:
                ATTACKS[(pid, uri, param, method)] = (next((i.get("attack", "") for i in a.get("instances", []) if i.get("uri") == uri and i.get("param") == param), ""), ev)
                findings.append((level, pid, uri, param, a.get("alert", pid) + _evidence(ev), name, method))
    return findings


def _evidence(ev):
    """The matched text for the summary line, kept on one line without backticks."""
    if not ev:
        return ""
    ev = re.sub(r"[`\r\n]", lambda m: "'" if m.group() == "`" else " ", ev[:60])
    return f" (matched `{ev}`)"


def nmap_findings(path):
    findings = []
    for line in open(path, encoding="utf-8"):
        if not line.startswith("Host:") or "Ports:" not in line:
            continue
        for m in re.finditer(r"(\d+)/open/tcp//([^/]*)", line):
            port = int(m.group(1))
            if port not in EXPECTED_PORTS:
                findings.append(("high", f"{port}/tcp", "host", "", f"Unexpected open port {port} ({m.group(2) or 'unknown'})", "nmap", ""))
    return findings


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--allowlist", required=True)
    p.add_argument("--zap", action="append", default=[])
    p.add_argument("--nmap")
    p.add_argument("--warn-rule", action="append", default=[], help="ZAP plugin id to report as a warning instead of failing")
    p.add_argument("--recheck", help="command that repeats a SQL injection request (exit 0 = it repeats); a hit that does not repeat is a warning")
    p.add_argument("--skip-site", help="host whose alerts are not findings (the scan's canary)")
    p.add_argument("--summary")
    p.add_argument("--failing-json", help="write the failing findings (not allowlisted) as a JSON list of {level, id, where, title, source}")
    a = p.parse_args()
    rules = load_allowlist(a.allowlist)
    warn_rules = set(a.warn_rule)
    findings = []
    for z in a.zap:
        name, path = z.split("=", 1)
        findings += zap_findings(name, path, a.skip_site)
    if a.nmap:
        findings += nmap_findings(a.nmap)
    out = ["### External scan", ""]
    failing = 0
    failed = []
    seen = set()
    listed = Counter()
    for level, pid, where, param, title, src, method in findings:
        if (pid, where, param, method) in seen:
            continue
        seen.add((pid, where, param, method))
        if allowed(rules, pid, where, param, method):
            out.append(f"- allowed: {title} on {where} ({src})")
            continue
        listed[(src, pid, level)] += 1
        # Capped only after the allowlist, so accepted instances cannot push a new one out of the report.
        if pid not in warn_rules and listed[(src, pid, level)] > 5:
            continue
        if pid in warn_rules and level in ("high", "fail"):
            level = "warning"
        elif a.recheck and pid in REPEAT_RULES and level in ("high", "fail") and not repeated(a.recheck.split(), pid, where, param, method):
            level = "warning"
            title += " (did not repeat)"
        out.append(f"- **{level}**: {title} [{pid}] on {where} ({src})")
        if level in ("high", "fail"):
            failing += 1
            failed.append({"level": level, "id": pid, "where": where, "title": title, "source": src})
    if not findings:
        out.append("No findings.")
    out.append("")
    out.append(f"{failing} finding(s) fail the check.")
    text = "\n".join(out)
    print(text)
    if a.summary:
        open(a.summary, "a", encoding="utf-8").write(text + "\n")
    if a.failing_json:
        json.dump(failed, open(a.failing_json, "w", encoding="utf-8"))
    return 1 if failing else 0


sys.exit(main())
