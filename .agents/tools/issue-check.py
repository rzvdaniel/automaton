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
TRUSTED_MOCK_AUTHORS = {"rzvdaniel", "rzvdaniel-bot"}
SCREEN_PATH = re.compile(r"(?:[\w./-]+\.vue\b|src/automaton-studio-vue/|src/automaton-vue/(?!docs)|\bapps?/[\w.-]+/web/)")
MOCK_LINK = re.compile(r"^Mock:\s*(?:<)?(?:https://github\.com/([\w.-]+/[\w.-]+)/issues/(\d+)#issuecomment-(\d+))(?:>)?\s*$", re.IGNORECASE)
NO_MOCK = re.compile(r"^No mock:\s*(.*)$", re.IGNORECASE)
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


def design_problem(text, number, repo, mock_author):
    """Why the Design section is not acceptable, or None. mock_author(repo, comment_id) returns the comment's login."""
    line = next((l.strip().lstrip("-*+ ").strip() for l in text.split("\n") if l.strip()), "")
    m = NO_MOCK.match(line)
    if m:
        return None if m.group(1).strip().strip("<>").lower() not in EMPTY else "Design (No mock needs a reason)"
    m = MOCK_LINK.match(line)
    if not m:
        return "Design (write `Mock: <link to a comment on this issue>` or `No mock: <reason>`)"
    link_repo, link_number, comment_id = m.groups()
    if number is not None and int(link_number) != number or repo and link_repo.lower() != repo.lower():
        return "Design (the mock link must point to a comment on this issue)"
    if (mock_author(link_repo, comment_id) or "").lower() not in TRUSTED_MOCK_AUTHORS:
        return "Design (the mock comment is missing or not by the owner or the bot)"
    return None


def missing(body, labels, number=None, repo=None, mock_author=lambda repo, comment_id: None):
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
    if SCREEN_PATH.search(body or "") and "agent:in-progress" not in labels:
        problem = design_problem(secs["design"], number, repo, mock_author) if "design" in secs else "Design (a screen change needs `Mock: <link to a comment on this issue>` or `No mock: <reason>`)"
        if problem:
            out.append(problem)
    if "lesson" in labels and not GATE_PATH.search(secs.get("gate", "")):
        out.append("Gate (a lesson names the file it adds or changes under .agents/tools/, .github/workflows/, scripts/ or a test file)")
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


AREA_HINT = ("Hint: this issue has no `area:` label, so an agent works on it alone. If the change touches one area only, "
             "add that label and it can run beside an issue of another area.")


def lacks_area(labels):
    return not any(l.startswith(("area:", "area/")) for l in labels)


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


def comment_author(repo, comment_id):
    try:
        return (api("GET", f"repos/{repo}/issues/comments/{comment_id}").get("user") or {}).get("login")
    except urllib.error.HTTPError:
        return None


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
    number = issue["number"]
    names = missing(issue.get("body"), labels, number, repo, lambda r, cid: comment_author(r, cid))
    existing = find_comment(repo, number)
    shape = any(n.startswith(("Gate", "Tools", "Done when (an item needing")) for n in names)
    if shape and "needs-shape" not in labels:
        api("POST", f"repos/{repo}/issues/{number}/labels", {"labels": ["needs-shape"]})
    hint = lacks_area(labels)
    if not names and "needs-shape" in labels:
        api("DELETE", f"repos/{repo}/issues/{number}/labels/needs-shape")
    if not names and not hint:
        if existing:
            api("DELETE", f"repos/{repo}/issues/comments/{existing['id']}")
        return "ok"
    text = comment_text(kind(labels, sections(issue.get("body"))), names) if names else MARKER
    if hint:
        text += "\n\n" + AREA_HINT
    if existing:
        if existing["body"] != text:
            api("PATCH", f"repos/{repo}/issues/comments/{existing['id']}", {"body": text})
    else:
        api("POST", f"repos/{repo}/issues/{number}/comments", {"body": text})
    return "flagged: " + ", ".join(names) if names else "ok (hint: no area label)"


if __name__ == "__main__":
    with open(os.environ["GITHUB_EVENT_PATH"], encoding="utf-8") as f:
        print(run(json.load(f), os.environ["GITHUB_REPOSITORY"]))
