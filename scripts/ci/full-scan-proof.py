#!/usr/bin/env python3
"""Proof block of the full scan from ZAP's log and JSON report: alerts by level, each job's status, requests sent by the active scans.
Prints counts only (never alert details) as markdown; exits 1 when a job did not run or ended on an error (#2346).
  full-scan-proof.py --log zap.log --report full.json --zap-version 2.17.1"""
import argparse, json, os, re, sys

JOBS = [("spiderAjax", 1, "Studio spider"), ("openapi", 1, "OpenAPI import"), ("activeScan", 2, "Active scans (API and Studio)")]
LEVELS = {3: "High", 2: "Medium", 1: "Low", 0: "Informational"}


def alert_counts(path):
    counts = dict.fromkeys(LEVELS.values(), 0)
    try:
        data = json.load(open(path, encoding="utf-8"))
    except (OSError, ValueError):
        return None
    for site in data.get("site", []):
        for alert in site.get("alerts", []):
            counts[LEVELS.get(int(alert.get("riskcode", 0)), "Informational")] += 1
    return counts


def job_status(log):
    rows, failed = [], False
    for job, expected, label in JOBS:
        started = len(re.findall(rf"Job {job} started", log))
        finished = len(re.findall(rf"Job {job} finished", log))
        errors = [l for l in log.splitlines() if re.search(rf"Job {job}\b.*\b(error|failed|exception)\b", l, re.I)]
        if errors:
            status = "error"
        elif started < expected or finished < expected:
            status = f"not run ({min(started, finished)} of {expected} finished)"
        else:
            status = "ok"
        failed |= status != "ok"
        rows.append((label, status))
    return rows, failed


def requests_sent(log):
    found = re.findall(r"Job activeScan.*?(\d+) requests", log)
    return sum(int(n) for n in found) if found else None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--log", required=True)
    ap.add_argument("--report", required=True)
    ap.add_argument("--zap-version", required=True)
    a = ap.parse_args()
    log = open(a.log, encoding="utf-8", errors="replace").read() if os.path.exists(a.log) else ""
    rows, failed = job_status(log)
    counts = alert_counts(a.report)
    sent = requests_sent(log)
    out = [f"**Proof of the scan** (ZAP {a.zap_version})", ""]
    out.append("- ZAP alerts before the filter: " + (", ".join(f"{k} {v}" for k, v in counts.items()) if counts is not None else "no report"))
    out += [f"- {label}: {status}" for label, status in rows]
    out.append(f"- Requests sent by the active scans: {sent if sent is not None else 'not reported by ZAP'}")
    print("\n".join(out))
    if counts is None:
        failed = True
    for label, status in rows:
        if status != "ok":
            print(f"::error::ZAP job '{label}': {status}", file=sys.stderr)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
