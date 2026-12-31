#!/usr/bin/env python3
"""Daily owner report (#2324): one issue per day in the private reports repository, written from GitHub data, no AI.

Usage: daily-report.py [--repo OWNER/REPO] [--reports-repo OWNER/REPO] [--board OWNER/NUMBER] [--owner LOGIN] [--dry-run]
Needs GH_TOKEN (the bot's). Prints only a one-line result: the report text goes to the issue and nowhere else (the run
logs of this repository are public).
"""
import argparse
import datetime as dt
import json
import re
import subprocess
import sys

REPORT_TITLE = re.compile(r"^Report (\d{4}-\d{2}-\d{2})$")
WATCHED_RUNS = ["Release install check", "Verify release", "Security full scan", "Release", "Package updates"]
UNREADABLE = "Could not be read this time; check the workflow run."


class Unreadable(Exception):
    pass


def cli_gh(args, stdin=None):
    p = subprocess.run(["gh", *args], input=stdin, capture_output=True, text=True)
    if p.returncode != 0:
        raise Unreadable()
    return p.stdout


def js(gh, args):
    try:
        return json.loads(gh(args) or "null")
    except ValueError as e:
        raise Unreadable() from e


def stamp(t):
    return t.strftime("%Y-%m-%dT%H:%M:%SZ")


def parse(s):
    return dt.datetime.strptime(s, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=dt.timezone.utc)


def link(url, title):
    return f"[{title}]({url})"


def version_key(v):
    return tuple(int(x) for x in v.split("."))


def last_report(gh, reports_repo):
    issues = js(gh, ["issue", "list", "-R", reports_repo, "--state", "all", "--limit", "30",
                     "--json", "title,createdAt,number,state"]) or []
    found = [i for i in issues if REPORT_TITLE.match(i["title"])]
    return found


TRUSTED = ("rzvdaniel", "rzvdaniel-bot")
BOARD_URL = "https://github.com/users/{owner}/projects/{num}"


def clean(text, limit=160):
    text = re.sub(r"https?://\S+|www\.\S+", "", text)
    text = re.sub(r"[@#\[\]()<>`*_|~]", "", text)
    return " ".join(text.split())[:limit]


def reason_sentence(text):
    text = clean(text, limit=1000)
    m = re.match(r"(.+?[.!?])(\s|$)", text)
    sentence = m.group(1) if m else text
    return sentence if len(sentence) <= 160 and "\n" not in sentence else ""


def inbox_card(gh, repo, number, since):
    issue = js(gh, ["issue", "view", str(number), "-R", repo, "--json", "createdAt,comments"])
    trusted = [c for c in issue.get("comments") or []
               if (c.get("author") or {}).get("login") in TRUSTED and c.get("createdAt", "") >= since]
    if trusted:
        return reason_sentence(trusted[-1]["body"])
    return "" if issue["createdAt"] >= since else None


def need_you(gh, repo, board, since):
    """Returns (cards that moved to Inbox in the window, other-card line, ready-to-deploy lines)."""
    owner, num = board.split("/")
    items = js(gh, ["project", "item-list", num, "--owner", owner, "--format", "json", "-L", "200"])["items"]
    inbox = [i["content"] for i in items if i.get("status") == "Inbox" and i.get("content", {}).get("type") == "Issue"]
    cards, others = [], 0
    for c in inbox:
        try:
            reason = inbox_card(gh, repo, c["number"], since)
        except (Unreadable, KeyError, TypeError):
            reason = ""
        if reason is None:
            others += 1
            continue
        cards.append(f"- {link(c['url'], '#%s %s' % (c['number'], clean(c['title'], 80)))}" + (f": {reason}" if reason else ""))
    rels = js(gh, ["release", "list", "-R", repo, "--limit", "30", "--json", "tagName,isDraft,isPrerelease,name"])
    versions = sorted({r["tagName"][len("server-v"):] for r in rels
                       if r["tagName"].startswith("server-v") and not r["isDraft"]
                       and re.fullmatch(r"\d+\.\d+\.\d+", r["tagName"][len("server-v"):])}, key=version_key)
    deployed = deployed_version(gh, repo)
    ready = [f"- Release {link(f'https://github.com/{repo}/releases/tag/server-v{v}', v)} is ready to deploy"
             for v in versions if deployed is None or version_key(v) > version_key(deployed)]
    older = f"Also {others} older cards in {link(BOARD_URL.format(owner=owner, num=num), 'Inbox')}." if others else ""
    return cards, older, ready


def deployed_version(gh, repo):
    runs = js(gh, ["run", "list", "-R", repo, "--workflow", "deploy-production.yml", "--status", "success",
                   "--limit", "1", "--json", "databaseId"])
    if not runs:
        return None
    jobs = js(gh, ["run", "view", str(runs[0]["databaseId"]), "-R", repo, "--json", "jobs"])["jobs"]
    for j in jobs:
        m = re.fullmatch(r"Deploy (\d+\.\d+\.\d+)", j["name"])
        if m:
            return m.group(1)
    raise Unreadable()


def shipped(gh, repo, since):
    lines = []
    rels = js(gh, ["release", "list", "-R", repo, "--limit", "30", "--json", "tagName,publishedAt,isDraft"])
    for r in rels:
        if not r["isDraft"] and r["tagName"].startswith("server-v") and r["publishedAt"] >= since:
            v = r["tagName"][len("server-v"):]
            lines.append(f"- Release {link(f'https://github.com/{repo}/releases/tag/' + r['tagName'], v)}")
    return lines


def failure_reason(gh, repo, run_id):
    jobs = js(gh, ["run", "view", str(run_id), "-R", repo, "--json", "jobs"])["jobs"]
    for j in jobs:
        if j.get("conclusion") != "failure":
            continue
        step = next((st["name"] for st in j.get("steps") or [] if st.get("conclusion") == "failure"), None)
        if step is None:
            continue
        notes = js(gh, ["api", f"repos/{repo}/check-runs/{j['databaseId']}/annotations"]) or []
        error = next((n["message"] for n in notes if n.get("annotation_level") == "failure"), None)
        return j["name"], step, clean(error) if error else None
    raise Unreadable()


RUN_FIELDS = "url,createdAt,databaseId,headBranch,event"


def on_main(run):
    return run.get("event") == "schedule" or run.get("headBranch") == "main"


def runs_of(gh, repo, wf, status, since):
    return js(gh, ["run", "list", "-R", repo, "--workflow", wf, "--status", status, "--created", f">={since}",
                   "--limit", "20", "--json", RUN_FIELDS]) or []


SCAN = "Security full scan"
FINDING_PREFIX = "Full scan finding:"


def scan_findings(gh, reports_repo):
    issues = js(gh, ["issue", "list", "-R", reports_repo, "--state", "all", "--search", f'"{FINDING_PREFIX}" in:title',
                     "--limit", "100", "--json", "title,state,body,comments"]) or []
    return [i for i in issues if i["title"].startswith(FINDING_PREFIX)]


def mentions(finding):
    """The issue body and every comment: the filing script comments the run on a finding it already knows."""
    return "\n".join([finding.get("body") or ""] + [c.get("body") or "" for c in finding.get("comments") or []])


def open_findings_link(reports_repo):
    q = FINDING_PREFIX.replace(" ", "+")
    return link(f"https://github.com/{reports_repo}/issues?q=is:issue+is:open+%22{q}%22+in:title", "Open findings")


def problems(gh, repo, since, reports_repo):
    """Returns (main lines, branch lines, count of main problems not followed by a passing run)."""
    main_lines, branch_lines, open_main = [], [], 0
    findings = scan_findings(gh, reports_repo)
    open_findings = sum(f["state"] == "OPEN" for f in findings)
    findings_shown = False
    for wf in WATCHED_RUNS:
        failed = sorted(runs_of(gh, repo, wf, "failure", since), key=lambda r: r["createdAt"])
        passed = [r["createdAt"] for r in runs_of(gh, repo, wf, "success", since)]
        groups = {}
        for r in failed:
            if not on_main(r):
                continue
            try:
                key = failure_reason(gh, repo, r["databaseId"])
            except (Unreadable, KeyError, TypeError):
                key = (None, None, None)
            groups.setdefault(key, []).append(r)
        for (job, step, error), runs in groups.items():
            latest = runs[-1]
            cited = [f for f in findings if any(r["url"] in mentions(f) for r in runs)]
            if wf == SCAN and cited:
                still = sum(f["state"] == "OPEN" for f in cited)
                open_main += still > 0
                findings_shown = True
                main_lines.append(f"- {SCAN} reported {len(cited)} finding{'s' * (len(cited) != 1)}, {still} still open. {open_findings_link(reports_repo)}")
                continue
            what = UNREADABLE if job is None else clean(f"{job}, step '{step}'") + (f" failed: {error}" if error else " failed")
            count = f" ({len(runs)} runs)" if len(runs) > 1 else ""
            fixed = any(t > latest["createdAt"] for t in passed)
            open_main += not fixed
            lines = "A later run passed." if fixed else "No run has passed since."
            main_lines.append(f"- {wf}: {what}{count}. {lines} {link(latest['url'], 'Latest failed run')}")
        branch = [r for r in failed if not on_main(r)]
        if branch:
            fixed = any(t > branch[-1]["createdAt"] for t in passed)
            tail = "a later one passed" if fixed else "none passed since"
            branch_lines.append(f"- {wf} on branches: {len(branch)} failed, {tail}. {link(branch[-1]['url'], 'Latest failed run')}")
    if open_findings and not findings_shown:
        open_main += 1
        main_lines.append(f"- {SCAN}: {open_findings} earlier finding{'s' * (open_findings != 1)} still open. {open_findings_link(reports_repo)}")
    deploys = js(gh, ["run", "list", "-R", repo, "--workflow", "deploy-production.yml", "--created", f">={since}",
                      "--limit", "20", "--json", "url,conclusion,createdAt"]) or []
    bad = [d for d in sorted(deploys, key=lambda d: d["createdAt"]) if d.get("conclusion") == "failure"]
    if bad:
        fixed = any(d.get("conclusion") == "success" and d["createdAt"] > bad[-1]["createdAt"] for d in deploys)
        open_main += not fixed
        main_lines.append(f"- Production deploy failed ({len(bad)} runs). {'A later run passed.' if fixed else 'No run has passed since.'} "
                          f"{link(bad[-1]['url'], 'Latest failed run')}")
    return main_lines, branch_lines, open_main


def issues_changed(gh, repo, since):
    out = {}
    for field in ("created", "closed"):
        out[field] = js(gh, ["issue", "list", "-R", repo, "--state", "all", "--search", f"{field}:>={since}",
                             "--limit", "100", "--json", "number,title,url"])
    return out


def old_prs(gh, repo, now):
    limit = stamp(now - dt.timedelta(days=1))
    prs = js(gh, ["pr", "list", "-R", repo, "--state", "open", "--limit", "100", "--json", "number,title,url,createdAt,author"])
    ours, updates = [], []
    for p in sorted(prs, key=lambda p: p["createdAt"]):
        if p["createdAt"] <= limit:
            lines = updates if "dependabot" in p["author"].get("login", "") else ours
            lines.append(f"- {link(p['url'], '#%d %s' % (p['number'], p['title']))} (open since {p['createdAt'][:10]})")
    return ours, updates


def build(gh, repo, board, now, since, owner, reports_repo):
    unreadable = []

    def part(name, fn, default):
        try:
            return fn()
        except (Unreadable, KeyError, TypeError, IndexError):
            unreadable.append(name)
            return default

    cards, older, ready = part("cards", lambda: need_you(gh, repo, board, since), ([], "", []))
    main_lines, branch_lines, open_main = part("runs", lambda: problems(gh, repo, since, reports_repo), ([], [], 0))
    ships = part("releases", lambda: shipped(gh, repo, since), [])
    changed = part("issues", lambda: issues_changed(gh, repo, since), None)
    prs, updates = part("pull requests", lambda: old_prs(gh, repo, now), ([], []))
    version = part("version", lambda: deployed_version(gh, repo), None)

    state = "could not check runs on main and production" if "runs" in unreadable else "all good on main and production" if not open_main else f"{open_main} problem{'s' * (open_main > 1)} on main or production"
    if version:
        state += f" ({version})"
    waiting = f"{len(cards)} card{'s' * (len(cards) != 1)} wait{'s' * (len(cards) == 1)} for you" if cards else "could not check the cards" if "cards" in unreadable else "nothing waits for you"
    out = [f"@{owner} {now:%a} {now.day} {now:%b}: {state}. {waiting}.", ""]
    if cards or ready or older:
        out += ["## Needs you", ""] + cards + ready + ([older] if older else []) + [""]
    if main_lines or branch_lines:
        out += ["## Problems", ""] + main_lines + branch_lines + [""]
    if ships:
        out += ["## Shipped", ""] + ships + [""]
    if prs:
        out += ["## Open pull requests older than a day", ""] + prs + [""]
    if updates:
        out += ["## Package updates waiting", ""] + updates + [""]
    if changed is not None and (changed["created"] or changed["closed"]):
        o, c = changed["created"], changed["closed"]
        out += [f"Activity: {len(o)} issues opened, {len(c)} closed.", "", "<details><summary>List</summary>", ""]
        out += [f"- Opened: {link(i['url'], '#%d %s' % (i['number'], i['title']))}" for i in o]
        out += [f"- Closed: {link(i['url'], '#%d %s' % (i['number'], i['title']))}" for i in c]
        out += ["", "</details>", ""]
    if unreadable:
        out += ["## Could not be read", "", f"{UNREADABLE} ({', '.join(unreadable)})", ""]
    return "\n".join(out)


def run(gh, repo, reports_repo, board, owner, now, dry_run=False):
    title = f"Report {now:%Y-%m-%d}"
    reports = last_report(gh, reports_repo)
    if not dry_run and any(r["title"] == title for r in reports):
        return "exists"
    since = stamp(now - dt.timedelta(days=1))
    if reports:
        since = max(reports, key=lambda r: r["createdAt"])["createdAt"]
    body = build(gh, repo, board, now, since, owner, reports_repo)
    if dry_run:
        return body
    gh(["issue", "create", "-R", reports_repo, "--title", title, "--body-file", "-"], stdin=body)
    for r in reports:
        if r["state"] == "OPEN":
            gh(["issue", "close", str(r["number"]), "-R", reports_repo])
    return "created"


def main(argv):
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", default="rzvdaniel/automaton")
    ap.add_argument("--reports-repo", default="rzvdaniel/automaton-reports")
    ap.add_argument("--board", default="rzvdaniel/17")
    ap.add_argument("--owner", default="rzvdaniel")
    ap.add_argument("--dry-run", action="store_true", help="print the report instead of creating the issue")
    a = ap.parse_args(argv)
    try:
        result = run(cli_gh, a.repo, a.reports_repo, a.board, a.owner, dt.datetime.now(dt.timezone.utc), a.dry_run)
        if a.dry_run:
            print(result)
            return 0
    except Unreadable:
        print("The report could not be written: the reports repository was not readable or writable.")
        return 1
    print(f"Daily report: {result}.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
