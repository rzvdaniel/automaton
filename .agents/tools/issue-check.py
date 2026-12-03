#!/usr/bin/env python3
"""Flag issues that lack the sections of the write-issue skill (the issue forms in .github/ISSUE_TEMPLATE).

Run by .github/workflows/issue-check.yml with the event payload in GITHUB_EVENT_PATH. The issue body is untrusted:
it is only parsed here, never run or put in a shell command, and the comment only repeats fixed section names.
"""
import json, os, re, sys, urllib.error, urllib.request

MARKER = "<!-- issue-check -->"
SKIP_LABELS = {"handover", "lessons", "dependencies", "dependency-advisory", "question"}
BUG = ["Problem", "Steps", "Result", "Expected", "Done when"]
FEATURE = ["Goal", "Example", "Suggestion", "Done when"]
OPTIONAL = ["Related", "Before work", "Gate", "Design"]
UI_AREAS = {"area:studio", "area:website", "area:apps"}
DESIGN_REF = re.compile(r"!\[[^\]]*\]\([^)\s]+\)|<img\b|https?://\S+|\b[\w./-]+\.(?:png|jpe?g|gif|webp|svg|html|fig)\b", re.IGNORECASE)
GATE_PATH = re.compile(r"(?:\.agents/tools/|\.github/workflows/|(?<![\w.-])scripts/|\btest_[\w.-]+\.py|[\w.-]+\.test\.[jt]sx?|[\w.-]+Tests?\.cs\b|\btest[\w-]*\.sh\b)")
HEADING = re.compile(r"^[ \t]*(?:#{1,6}[ \t]*)?(?:\*\*|__)?([A-Za-z][A-Za-z ]*?)[ \t]*:?(?:\*\*|__)?[ \t]*:?[ \t]*$")
EMPTY = {"", "_no response_", "no response", "n/a", "none", "tbd", "todo"}
UNTICKED_BOX = re.compile(r"^[ \t]*(?:[-*+]|\d+\.)[ \t]*\[[ \t]*\]", re.MULTILINE)
LIST_ITEM = re.compile(r"^[ \t]*(?:[-*+]|\d+\.)[ \t]+(?:\[[ xX]\][ \t]+)?(.*)")
BANNED_TOOL = re.compile(r"\b(codex|gemini|antigravity)\b", re.IGNORECASE)
BANNED_TOOL_META = re.compile(r"\b(names?|named|banned?|forbidden|blocklist|denylist)\b", re.IGNORECASE)
HUMAN_BROWSER = re.compile(
    r"\b(?:"
    r"manually|manual\s+(?:check|test|verif|review|confirm|inspect)\w*|"
    r"eyeball(?:ed|ing|s)?|"
    r"visually|visual(?!\s+studio\b)(?:\s+(?:check|verify|verification|inspect|inspection|confirm|confirmation|review))?|"
    r"in\s+a\s+browser|via\s+browser|browser\s+(?:check|verification|test|session)|browser|"
    r"(?:light\s+and\s+dark\s+mode|dark\s+mode|light\s+mode)|"
    r"by\s+hand|"
    r"looks?\s+(?:nice|good|right|correct|ok(?:ay)?|fine)"
    r")\b|"
    r"\b(?:human|owner|someone|reviewer)\b[^.\n]{0,20}?\b(?:checks?|verif(?:y|ies|ication)|validat(?:e[sd]?|ion)|"
    r"confirms?|reviews?|tests?|looks?|approves?|signs?\s+off)\b|"
    r"\b(?:checked|verified|validated|confirmed|reviewed|tested|approved)\s+by\s+(?:the\s+)?(?:human|owner|someone|reviewer)\b",
    re.IGNORECASE,
)
AUTOMATED_CHECK = re.compile(
    r"\b(?:"
    r"playwright|screenshots?|snapshot(?:\s+tests?)?|curl|"
    r"dotnet\s+test|pytest|unittest|npm\s+(?:run|test)|vue-tsc|"
    r"unit\s+tests?|integration\s+tests?|smoke\s+tests?|"
    r"install[- ]check|issue-check|merge[- ]gate|"
    r"ci(?:\s+run)?|github\s+actions"
    r")\b",
    re.IGNORECASE,
)
CHECK_RE = re.compile(
    r"\b(?:"
    r"test[- ]server|install[- ]check|ci(?:\s+run)?|workflow|github\s+actions|"
    r"throwaway|runner-02|local(?:ly)?|"
    r"unit\s+test(?:s)?|integration\s+test(?:s)?|smoke\s+test(?:s)?|"
    r"dotnet\s+test|pytest|unittest|npm\s+run|vue-tsc|"
    r"issue-check|merge[- ]gate|curl|playwright|browser|"
    r"studio|cli|api|mcp|runner|website|store"
    r")\b",
    re.IGNORECASE,
)


def sections(body):
    """Map known section name (lowercase) to its text; a section ends at the next known heading."""
    known = {n.lower() for n in BUG + FEATURE + OPTIONAL}
    out, cur = {}, None
    for line in (body or "").replace("\r\n", "\n").split("\n"):
        m = HEADING.match(line)
        if m and m.group(1).strip().lower() in known and (m.group(0).lstrip().startswith(("#", "*", "_")) or m.group(0).rstrip().endswith(":")):
            cur = m.group(1).strip().lower()
            out.setdefault(cur, [])
        elif cur is not None:
            out[cur].append(line)
    return {k: "\n".join(v).strip() for k, v in out.items()}


def kind(labels, secs):
    return "bug" if "bug" in labels or "problem" in secs else "feature"


def done_when_items(text):
    """Split Done when into logical items (bullet/numbered items with continuation lines, or one block)."""
    items = []
    for line in text.split("\n"):
        m = LIST_ITEM.match(line)
        if m:
            items.append(m.group(1).strip())
        elif line.strip():
            if items:
                items[-1] += " " + line.strip()
            else:
                items.append(line.strip())
    return [i for i in items if i]


def banned_tool_use(body):
    """True when a line names Codex, Gemini or Antigravity as a tool, outside rule-talk about the names."""
    for line in (body or "").split("\n"):
        if BANNED_TOOL.search(line) and not BANNED_TOOL_META.search(line):
            return True
    return False


INSTALL_CHECK = re.compile(r"release-install-check|install[- ]check", re.IGNORECASE)
BRANCH_RUN = re.compile(r"\bbranch (?:run|install[- ]check)\b|\b(?:on|of|from) (?:a|the|this|its) branch\b", re.IGNORECASE)
BRANCH_META = re.compile(r"\b(?:refuses?|never|no|without)\b[^.]{0,60}\bbranch\b", re.IGNORECASE)


def asks_branch_check(item):
    """True when a Done when item asks for a branch run of the install check (#2141)."""
    return bool(INSTALL_CHECK.search(item) and BRANCH_RUN.search(item) and not BRANCH_META.search(item))


def missing(body, labels):
    """Names of required sections that are absent, plus Done when and Before work readiness checks."""
    secs = sections(body)
    required = BUG if kind(labels, secs) == "bug" else FEATURE
    out = [n for n in required if n.lower() not in secs]
    if "Done when" not in out:
        dw = secs["done when"].strip()
        if dw.lower() in EMPTY:
            out.append("Done when (empty)")
        else:
            items = done_when_items(dw)
            if any(not CHECK_RE.search(item) for item in items):
                out.append("Done when (each item must say how and where an agent checks it, e.g. test server, install check, CI run)")
            if any(HUMAN_BROWSER.search(item) and not AUTOMATED_CHECK.search(item) for item in items):
                out.append("Done when (an item needing a human or a browser session must name the check that runs it, e.g. Playwright)")
            if any(asks_branch_check(item) for item in items):
                out.append("Done when (no branch run of the install check: the release runs it once for everything merged)")
    if "lesson" in labels and not GATE_PATH.search(secs.get("gate", "")):
        out.append("Gate (a lesson names the file it adds or changes under .agents/tools/, .github/workflows/, scripts/ or a test file)")
    if UI_AREAS & set(labels) and not DESIGN_REF.search(secs.get("design", "")):
        out.append("Design (a UI issue holds an image or a link to the design, plus the files an agent can read)")
    if banned_tool_use(body):
        out.append("Tools (names Codex, Gemini or Antigravity as an agent tool to use or keep)")
    if "before work" in secs and UNTICKED_BOX.search(secs["before work"]):
        out.append("Before work (unticked prerequisite)")
    return out


def comment_text(kind_, names):
    items = "\n".join(f"- {n}" for n in names)
    return (f"{MARKER}\nThis {kind_} issue needs attention before an agent can pick it up:\n\n{items}\n\n"
            "Fix these as the issue form and the write-issue skill describe (bold or `###` headings, a check and "
            "where to run it per Done when item, and ticked Before work boxes). "
            "This comment goes away once the issue is ready.")


def api(method, path, data=None):
    req = urllib.request.Request("https://api.github.com/" + path, method=method,
                                 data=None if data is None else json.dumps(data).encode(),
                                 headers={"Authorization": "Bearer " + os.environ["GITHUB_TOKEN"],
                                          "Accept": "application/vnd.github+json", "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req) as r:
            raw = r.read()
            return json.loads(raw) if raw else None
    except urllib.error.HTTPError as e:
        if e.code == 404 and method == "DELETE":
            return None
        raise


def find_comment(repo, number):
    page = 1
    while True:
        items = api("GET", f"repos/{repo}/issues/{number}/comments?per_page=100&page={page}")
        for c in items:
            if c["body"].startswith(MARKER) and c.get("user", {}).get("login") == "github-actions[bot]":
                return c
        if len(items) < 100:
            return None
        page += 1


def run(event, repo):
    issue = event["issue"]
    labels = {l["name"] for l in issue.get("labels", [])}
    title = issue.get("title") or ""
    if SKIP_LABELS & labels or "pull_request" in issue or re.match(r"^Release \d+\.\d+\.\d+", title):
        return "skipped"
    number, names = issue["number"], missing(issue.get("body"), labels)
    existing = find_comment(repo, number)
    shape = any(n.startswith(("Gate", "Design", "Tools", "Done when (an item needing")) for n in names)
    if shape and "needs-shape" not in labels:
        api("POST", f"repos/{repo}/issues/{number}/labels", {"labels": ["needs-shape"]})
    if not names:
        if "needs-shape" in labels:
            api("DELETE", f"repos/{repo}/issues/{number}/labels/needs-shape")
        if existing:
            api("DELETE", f"repos/{repo}/issues/comments/{existing['id']}")
        return "ok"
    text = comment_text(kind(labels, sections(issue.get("body"))), names)
    if existing:
        if existing["body"] != text:
            api("PATCH", f"repos/{repo}/issues/comments/{existing['id']}", {"body": text})
    else:
        api("POST", f"repos/{repo}/issues/{number}/comments", {"body": text})
    return "flagged: " + ", ".join(names)


if __name__ == "__main__":
    with open(os.environ["GITHUB_EVENT_PATH"], encoding="utf-8") as f:
        print(run(json.load(f), os.environ["GITHUB_REPOSITORY"]))
