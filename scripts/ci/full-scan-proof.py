#!/usr/bin/env python3
"""Proof block of the full scan from ZAP's log and JSON report: alerts by level, each job's status, requests sent by the active scans.
Prints counts only (never alert details) as markdown; exits 1 when a job did not run or ended on an error (#2346).
  full-scan-proof.py --log zap.log --report full.json --zap-version 2.17.1 [--summary summary.json]
--summary also writes the machine-readable summary (#2360): counts and statuses only, no alert title, URL or evidence."""
import argparse, json, os, re, sys, time

JOBS = [("spiderAjax", 1, "Studio spider"), ("openapi", 1, "OpenAPI import"), ("activeScan", 3, "Active scans (API, Studio and canary)")]
LEVELS = {3: "High", 2: "Medium", 1: "Low", 0: "Informational"}


def is_canary(site, host):
    return bool(host) and host in site.get("@host", site.get("@name", ""))


def canary_found(path, host, rule):
    try:
        data = json.load(open(path, encoding="utf-8"))
    except (OSError, ValueError):
        return False
    return any(str(alert.get("pluginid")) == rule for site in data.get("site", []) if is_canary(site, host) for alert in site.get("alerts", []))


def alert_counts(path, canary_host=None):
    counts = dict.fromkeys(LEVELS.values(), 0)
    try:
        data = json.load(open(path, encoding="utf-8"))
    except (OSError, ValueError):
        return None
    for site in data.get("site", []):
        if is_canary(site, canary_host):
            continue
        for alert in site.get("alerts", []):
            counts[LEVELS.get(int(alert.get("riskcode", 0)), "Informational")] += 1
    return counts


AUTH_FAILURE_LIMIT = int(os.environ.get("ZAP_AUTH_FAILURE_LIMIT_PERCENT", "90"))


def percent(node):
    for key in ("percentage", "percent", "statistic", "value", "rate"):
        try:
            return float(node[key])
        except (KeyError, TypeError, ValueError):
            pass
    return None


def insights(path):
    """Returns (stopping insight, auth failure rates by site) from ZAP's JSON report; both empty when absent."""
    try:
        data = json.load(open(path, encoding="utf-8"))
    except (OSError, ValueError):
        return None, []
    stopping = data.get("stoppingInsight") if isinstance(data, dict) else None
    rates, stack = [], [data]
    while stack:
        node = stack.pop()
        if isinstance(node, dict):
            if any(isinstance(v, str) and v == "insight.auth.failure" for v in node.values()) and node is not stopping:
                rates.append((node.get("site", "?"), percent(node)))
            stack.extend(node.values())
        elif isinstance(node, list):
            stack.extend(node)
    if isinstance(stopping, dict) and stopping.get("insight") == "insight.auth.failure":
        rates.append((stopping.get("site", "?"), percent(stopping)))
    return stopping, rates


KEY_ACCEPTED_MIN_PERCENT = 20


def probe_counts(path):
    counts = {}
    try:
        for line in open(path, encoding="utf-8"):
            code, n = line.split()
            counts[code] = int(n)
    except (OSError, TypeError, ValueError):
        pass
    return counts


def key_rejected(counts):
    total = sum(counts.values())
    return total > 0 and (counts.get("200", 0) * 100 < KEY_ACCEPTED_MIN_PERCENT * total or all(c in ("401", "403") for c in counts))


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


JOB_KEYS = ["spider", "import", "active_scans"]


def summary(a, rows, counts, stopping, rates, probe, problems, failed):
    reasons = problems + [f"{label}: {status}" for label, status in rows if status != "ok"]
    if counts is None:
        reasons.append("no report")
    started = os.environ.get("SCAN_STARTED_EPOCH", "")
    return {
        "schema_version": 1,
        "date": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "run_id": os.environ.get("GITHUB_RUN_ID", ""),
        "run_url": os.environ.get("RUN_URL", ""),
        "server_version": a.server_version,
        "zap_version": a.zap_version,
        "result": "fail" if failed else "pass",
        "reason": reasons[0] if reasons else "all checks passed",
        "duration_minutes": round((time.time() - int(started)) / 60) if started.isdigit() else None,
        "alerts": {k.lower(): v for k, v in (counts or {}).items()},
        "failing_findings": len(reasons),
        "jobs": {key: ("ok" if status == "ok" else "not run" if status.startswith("not run") else "error") for key, (_, status) in zip(JOB_KEYS, rows)},
        "stopped_early": bool(stopping),
        "auth_failure_share": {site: pct for site, pct in rates},
        "key_probe": {"answered": probe.get("200", 0), "probed": sum(probe.values()), "refused": probe.get("401", 0) + probe.get("403", 0)} if probe else None,
        "report_folder": None,
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--log", required=True)
    ap.add_argument("--report", required=True)
    ap.add_argument("--zap-version", required=True)
    ap.add_argument("--summary", help="write the machine-readable summary here")
    ap.add_argument("--server-version", default="unknown")
    ap.add_argument("--canary-host", help="host of the planted weakness; its alerts are not counted")
    ap.add_argument("--canary-rule", help="ZAP plugin id the scan must report on the canary")
    ap.add_argument("--probe", help="lines of '<status> <count>' from the key probe")
    a = ap.parse_args()
    log = open(a.log, encoding="utf-8", errors="replace").read() if os.path.exists(a.log) else ""
    rows, failed = job_status(log)
    counts = alert_counts(a.report, a.canary_host)
    sent = requests_sent(log)
    stopping, rates = insights(a.report)
    probe = probe_counts(a.probe) if a.probe else {}
    judge_auth = not probe or key_rejected(probe)
    problems = []
    if stopping:
        problems.append(f"ZAP stopped the scan early: {stopping.get('level', '?')} {stopping.get('insight', '?')} on {stopping.get('site', '?')}")
    problems += [f"authentication failure share {pct:g} percent on {site} is above the limit of {AUTH_FAILURE_LIMIT}" for site, pct in rates if judge_auth and pct is not None and pct > AUTH_FAILURE_LIMIT]
    canary = canary_found(a.report, a.canary_host, a.canary_rule) if a.canary_host and a.canary_rule else None
    if canary is False:
        problems.append(f"the canary finding (ZAP rule {a.canary_rule} on {a.canary_host}) was not reported: the scan cannot be trusted to find a bug")
    out = [f"**Proof of the scan** (ZAP {a.zap_version})", ""]
    out.append("- ZAP alerts before the filter: " + (", ".join(f"{k} {v}" for k, v in counts.items()) if counts is not None else "no report"))
    out += [f"- {label}: {status}" for label, status in rows]
    out.append(f"- Requests sent by the active scans{' (canary included)' if a.canary_host else ''}: {sent if sent is not None else 'not reported by ZAP'}")
    if canary is not None:
        out.append(f"- Canary finding (rule {a.canary_rule}): " + ("found" if canary else "NOT found"))
    out.append("- ZAP stopped early: " + (f"yes ({stopping.get('level', '?')} {stopping.get('insight', '?')} on {stopping.get('site', '?')})" if stopping else "no"))
    suffix = "" if judge_auth else " (ZAP measure, key accepted)"
    out += [f"- Authentication failures on {site}: " + (f"{pct:g} percent" if pct is not None else "rate not reported") + suffix for site, pct in rates]
    if probe:
        total, answered = sum(probe.values()), probe.get("200", 0)
        out.append(f"- Coverage: {answered} of {total} probed endpoints answered the key, {probe.get('401', 0)} need a session")
    out += [f"- FAILED: {p}" for p in problems]
    print("\n".join(out))
    failed |= bool(problems)
    if counts is None:
        failed = True
    if a.summary:
        with open(a.summary, "w", encoding="utf-8") as f:
            json.dump(summary(a, rows, counts, stopping, rates, probe, problems, failed), f, indent=2)
    for label, status in rows:
        if status != "ok":
            print(f"::error::ZAP job '{label}': {status}", file=sys.stderr)
    for p in problems:
        print(f"::error::{p}", file=sys.stderr)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
