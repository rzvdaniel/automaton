#!/usr/bin/env python3
"""Daily owner report (#2324): one issue per day in the private reports repository, written from GitHub data, no AI.

Usage: daily-report.py [--repo OWNER/REPO] [--reports-repo OWNER/REPO] [--board OWNER/NUMBER] [--owner LOGIN]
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
WATCHED_RUNS = ["Release install check", "Verify release", "Security full scan", "Publish Automaton Server"]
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


def inbox_card(gh, repo, number, since):
    issue = js(gh, ["issue", "view", str(number), "-R", repo, "--json", "createdAt,comments"])
    trusted = [c for c in issue.get("comments") or []
               if (c.get("author") or {}).get("login") in TRUSTED and c.get("createdAt", "") >= since]
    if trusted:
        return clean(trusted[-1]["body"])
    return "" if issue["createdAt"] >= since else None


def need_you(gh, repo, board, since):
    owner, num = board.split("/")
    items = js(gh, ["project", "item-list", num, "--owner", owner, "--format", "json", "-L", "200"])["items"]
    inbox = [i["content"] for i in items if i.get("status") == "Inbox" and i.get("content", {}).get("type") == "Issue"]
    lines, others = [], 0
    for c in inbox:
        try:
            reason = inbox_card(gh, repo, c["number"], since)
        except (Unreadable, KeyError, TypeError):
            reason = ""
        if reason is None:
            others += 1
            continue
        lines.append(f"- Inbox: {link(c['url'], '#%s %s' % (c['number'], c['title']))}" + (f": {reason}" if reason else ""))
    rels = js(gh, ["release", "list", "-R", repo, "--limit", "30", "--json", "tagName,isDraft,isPrerelease,name"])
    versions = sorted({r["tagName"][len("server-v"):] for r in rels
                       if r["tagName"].startswith("server-v") and not r["isDraft"]
                       and re.fullmatch(r"\d+\.\d+\.\d+", r["tagName"][len("server-v"):])}, key=version_key)
    deployed = deployed_version(gh, repo)
    for v in [v for v in versions if deployed is None or version_key(v) > version_key(deployed)]:
        lines.append(f"- Ready to deploy, not deployed: {link(f'https://github.com/{repo}/releases/tag/server-v{v}', v)}")
    if others:
        lines.append(f"- {others} other cards in {link(BOARD_URL.format(owner=owner, num=num), 'Inbox')}")
    return lines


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


def releases(gh, repo, since):
    lines = []
    rels = js(gh, ["release", "list", "-R", repo, "--limit", "30", "--json", "tagName,publishedAt,isDraft"])
    for r in rels:
        if not r["isDraft"] and r["tagName"].startswith("server-v") and r["publishedAt"] >= since:
            lines.append(f"- Published: {link(f'https://github.com/{repo}/releases/tag/' + r['tagName'], r['tagName'][len('server-v'):])}")
    runs = js(gh, ["run", "list", "-R", repo, "--workflow", "deploy-production.yml", "--created", f">={since}",
                   "--limit", "20", "--json", "url,conclusion,status,createdAt"])
    for r in runs:
        lines.append(f"- Production deploy: {link(r['url'], r['conclusion'] or r['status'])}")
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


def failed_runs(gh, repo, since):
    groups = {}
    for wf in WATCHED_RUNS:
        runs = js(gh, ["run", "list", "-R", repo, "--workflow", wf, "--status", "failure", "--created", f">={since}",
                       "--limit", "20", "--json", "url,displayTitle,createdAt,databaseId"])
        for r in sorted(runs, key=lambda r: r["createdAt"]):
            try:
                key = (wf, *failure_reason(gh, repo, r["databaseId"]))
            except (Unreadable, KeyError, TypeError):
                key = (wf, None, None, None)
            groups.setdefault(key, []).append(r)
    lines = []
    for (wf, job, step, error), runs in groups.items():
        latest = runs[-1]
        what = UNREADABLE if job is None else clean(f"{job}, step '{step}'") + (f" failed: {error}" if error else " failed")
        count = f" ({len(runs)} runs, latest)" if len(runs) > 1 else ""
        lines.append(f"- {wf}: {what}{count} {link(latest['url'], latest['displayTitle'])}")
    return lines


def issues_changed(gh, repo, since):
    lines = []
    for field, verb in (("created", "Opened"), ("closed", "Closed")):
        found = js(gh, ["issue", "list", "-R", repo, "--state", "all", "--search", f"{field}:>={since}",
                        "--limit", "100", "--json", "number,title,url"])
        lines += [f"- {verb}: {link(i['url'], '#%d %s' % (i['number'], i['title']))}" for i in found]
    return lines


def old_prs(gh, repo, now):
    limit = stamp(now - dt.timedelta(days=1))
    prs = js(gh, ["pr", "list", "-R", repo, "--state", "open", "--limit", "100", "--json", "number,title,url,createdAt,author"])
    return [f"- {link(p['url'], '#%d %s' % (p['number'], p['title']))} (open since {p['createdAt'][:10]})"
            for p in prs if p["createdAt"] <= limit and "dependabot" not in p["author"].get("login", "")]


def build(gh, repo, board, now, since, owner):
    sections = [("Needs you", lambda: need_you(gh, repo, board, since)),
                ("Releases and deploys", lambda: releases(gh, repo, since)),
                ("Failed runs", lambda: failed_runs(gh, repo, since)),
                ("Issues opened and closed", lambda: issues_changed(gh, repo, since)),
                ("Open pull requests older than a day", lambda: old_prs(gh, repo, now))]
    out = [f"@{owner} Report {now:%Y-%m-%d}, covering {since} to {stamp(now)}.", ""]
    for n, (title, fn) in enumerate(sections, 1):
        out += [f"## {n}. {title}", ""]
        try:
            lines = fn()
            out += lines or ["Nothing in this section."]
        except (Unreadable, KeyError, TypeError, IndexError):
            out.append(UNREADABLE)
        out.append("")
    return "\n".join(out)


def run(gh, repo, reports_repo, board, owner, now):
    title = f"Report {now:%Y-%m-%d}"
    reports = last_report(gh, reports_repo)
    if any(r["title"] == title for r in reports):
        return "exists"
    since = stamp(now - dt.timedelta(days=1))
    if reports:
        since = max(reports, key=lambda r: r["createdAt"])["createdAt"]
    body = build(gh, repo, board, now, since, owner)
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
    a = ap.parse_args(argv)
    try:
        result = run(cli_gh, a.repo, a.reports_repo, a.board, a.owner, dt.datetime.now(dt.timezone.utc))
    except Unreadable:
        print("The report could not be written: the reports repository was not readable or writable.")
        return 1
    print(f"Daily report: {result}.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
