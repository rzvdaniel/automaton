#!/usr/bin/env python3
"""Check a pull request against the merge gate in .agents/skills/pr-review/SKILL.md.

Usage: python3 .agents/tools/merge-gate.py <pr-number> [--repo owner/name] [--merge] [--skip-ci]
       python3 .agents/tools/merge-gate.py <pr-number> --record main|security --result <file> --commit <sha> [--repo owner/name]

Prints one line per check and exits 0 when the pull request may be merged, 1 when it may not.
With --merge it also squash-merges the checked commit, and only when every check passes. Agents merge only
this way, never with gh pr merge directly.
The "ci" row also fails when a check that the base branch's rules require has not started on the commit (#2937), or when
those rules cannot be read. A required check counts only from a workflow file that the base branch has, and checks with the
same name from different workflows must all be green, so a pull request cannot replace a check with its own (#2956).
With --skip-ci the "ci" row is not evaluated: the CI job running the gate uses it, because the other checks are
required by branch protection and the gate job would otherwise wait for itself.
Reviews count only as records (#2119): GitHub reviews (approve or request changes) by rzvdaniel-warden whose first line is
"automaton-review: <main|security> <sha> <approve|changes>". --record validates a reviewer's result file ({"verdict":
"approve"|"changes", "tier": "low"|"medium"|"high", "findings": [{"severity": "important"|"nit"|"pre-existing", "file",
"line", "summary"}]}) and posts it as such a review of <sha> (a PR opened outside the agent runs is recorded the same
way). Exit 3: the result is missing or malformed, nothing is posted. The gate never counts the PR's author, counts only
the final commit (a new commit invalidates the records) and rejects edited reviews.
Requires the gh CLI.
"""
import fnmatch
import json
import os
import re
import subprocess
import sys
from pathlib import Path
from urllib.parse import quote

EXIT_WAITING = 3
REVIEWER = "rzvdaniel-warden"  # the only login whose review records count
ROOT = Path(__file__).resolve().parents[2]
SECURITY_MARKER = "# --- security pass ---"
# A change is low risk when every file is documentation for people: Markdown in these places and nothing else.
# Skills, AGENTS.md, templates and the guidance shipped to users' agents steer agents, so they are never low.
PEOPLE_DOCS = ("docs/",)
TRUSTED = {"OWNER", "MEMBER", "COLLABORATOR"}
CLOSING_NUM = re.compile(r"\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s+#(\d+)", re.I)
PART_OF = re.compile(r"\bpart of\s+#\d+", re.I)
CLOSING = re.compile(r"\b(close[sd]?|fix(e[sd])?|resolve[sd]?)\s+#\d+", re.I)
GREEN = {"SUCCESS", "SKIPPED", "NEUTRAL"}
FULL_SCAN_PATHS = re.compile(r"^(scripts/ci/(release-full-scan|report-full-scan-failure|full-scan-freshness|zap-full-plan|scan-report|zap-exit|scan-cleanup|release-install-check|scan-allowlist|api-scan-exclude|sqli-repeat|zap-short-plan)|\.github/workflows/security-full-scan)")
# A pull request that deletes more than this many lines of src/ (or removes a project) is high: a revert brings the
# code back but not what ran in between.
REMOVAL_LINES = 500
# Proof "How verified" must contain, by what the PR changes: (area, matches a changed path, proof kind).
# Docs, tests, CI and dependency bumps match no rule and need no extra proof.
UI_ROOTS = ("src/automaton-studio-vue/", "src/automaton-vue/")
SCRIPT_EXT = (".sh", ".ps1", ".mjs", ".py")
UI_FILES = re.compile(r"\.(vue|css|scss|html|[jt]sx?)$")
NOT_UI = re.compile(r"/docs/")
TEST_FILE = re.compile(r"(/UnitTests/|/tests?/|/__tests__/|\.(test|spec)\.(vue|[jt]sx?)$)")
PROOF_RULES = (
    ("UI", lambda p: (p.startswith(UI_ROOTS) and bool(UI_FILES.search(p)) or p.endswith(".vue")) and not TEST_FILE.search(p) and not NOT_UI.search(p), "image"),
    ("app UI", lambda p: p.startswith(("app/", "apps/", "wallpapers/")) and bool(UI_FILES.search(p)), "image"),
    ("API/CLI/scripts", lambda p: (p.startswith("src/") and p.endswith(".cs") and not TEST_FILE.search(p))
     or (p.startswith(("scripts/", "docker/")) and p.endswith(SCRIPT_EXT) and not TEST_FILE.search(p))
     or (p.startswith("docker/") and not p.endswith((".md", ".json")))
     or p.startswith("docker-compose"), "code"),
)
PROOF_HINT = {"image": "a screenshot (markdown image or <img>)",
              "code": "a fenced code block with the command and its output"}
IMAGE = re.compile(r"!\[[^\]]*\]\([^)]+\)|<img\b", re.I)
FENCE = re.compile(r"^[ \t]*(```|~~~)[^\n]*\n.*?\n[ \t]*(```|~~~)", re.M | re.S)


def _patterns(lines) -> list[str]:
    parts = (line.split("#", 1)[0].split() for line in lines)
    return [items[0] for items in parts if items]


def owner_patterns(text: str) -> list[str]:
    """High-tier paths: everything above the security-pass marker."""
    return _patterns(text.split(SECURITY_MARKER, 1)[0].splitlines())


def security_patterns(text: str) -> list[str]:
    """Medium-tier paths whose review must include a security pass: everything below the marker."""
    parts = text.split(SECURITY_MARKER, 1)
    return _patterns(parts[1].splitlines()) if len(parts) == 2 else []


def matches(path: str, pattern: str) -> bool:
    if pattern.startswith("/"):
        pattern = pattern[1:]
        return path.startswith(pattern) if pattern.endswith("/") else fnmatch.fnmatch(path, pattern)
    if pattern.endswith("/"):
        return f"/{pattern}" in f"/{path}"
    return fnmatch.fnmatch(path, pattern) or fnmatch.fnmatch(path.rsplit("/", 1)[-1], pattern)


def is_low(path: str) -> bool:
    return path.endswith(".md") and (path == "README.md" or path.startswith(PEOPLE_DOCS))


def path_tier(paths: list[str], patterns: list[str]) -> str:
    if any(matches(path, pattern) for path in paths for pattern in patterns):
        return "high"
    return "low" if paths and all(is_low(path) for path in paths) else "medium"


def removal(files: list[dict]) -> str:
    """Why the files delete too much of src/ (a reason, or "" when they do not). Each file: path, status, deletions."""
    projects = [item["path"] for item in files if item["status"] == "removed" and item["path"].endswith(".csproj")]
    if projects:
        return "removes a project: " + ", ".join(projects)
    lines = sum(item["deletions"] for item in files if item["path"].startswith("src/"))
    return f"deletes {lines} lines of src/ (more than {REMOVAL_LINES})" if lines > REMOVAL_LINES else ""


def read_review(review: dict) -> dict:
    """The verdict, tier and security section of a formal GitHub review. Only the release report reads these, for PRs
    merged before review records (#2119); the gate itself ignores them."""
    body = review.get("body") or ""
    first = next((line.strip().strip("*# ").upper() for line in body.splitlines() if line.strip()), "")
    state = review.get("state", "")
    if state == "CHANGES_REQUESTED" or first.startswith("CHANGES NEEDED"):
        verdict = "changes"
    elif state == "APPROVED" or first.startswith("APPROVE"):
        verdict = "approve"
    else:
        verdict = "none"
    tier = re.search(r"^\W*Tier\W+(low|medium|high)\b", body, re.I | re.M)
    return {"verdict": verdict, "tier": tier.group(1).lower() if tier else None,
            "security": bool(re.search(r"^\W*Security\W*:", body, re.I | re.M)),
            "commit": (review.get("commit") or {}).get("oid")}


RECORD_HEAD = re.compile(r"\Aautomaton-review: (main|security) ([0-9a-f]{40}) (approve|changes)[ \t]*(?:\r?\n|\Z)")
SEVERITIES = ("important", "nit", "pre-existing")
RESULT_VERDICTS = ("approve", "changes")


def login_of(item: dict) -> str | None:
    return (item.get("author") or {}).get("login")


def is_edited(review: dict) -> bool:
    """GraphQL's fields; `gh pr view --json reviews` reports includesCreatedEdit false even for an edited review."""
    return bool(review.get("lastEditedAt") or review.get("includesCreatedEdit"))


def read_record(review: dict, author: str) -> dict | None:
    """A review record: an unedited GitHub review by REVIEWER whose first line is 'automaton-review: <main|security>
    <sha> <verdict>' and was submitted on that sha. Other logins and the PR's author never count (#2119). A request for
    changes stays one even when dismissed; an approval counts only while GitHub still shows it as APPROVED."""
    login = login_of(review)
    found = RECORD_HEAD.match(review.get("body") or "")
    commit = (review.get("commit") or {}).get("oid")
    if not found or login != REVIEWER or login == author or is_edited(review) or found.group(2) != commit:
        return None
    state = review.get("state")
    if found.group(3) == "changes" or state == "CHANGES_REQUESTED":
        verdict = "changes"
    else:
        verdict = "approve" if state == "APPROVED" else "none"
    tier = re.search(r"^\W*Tier\W+(low|medium|high)\b", review["body"], re.I | re.M)
    return {"kind": found.group(1), "commit": commit, "verdict": verdict,
            "tier": tier.group(1).lower() if tier else None, "at": review.get("submittedAt") or ""}


def parse_result(text: str) -> dict | None:
    """Validate the fixed result a reviewer writes: {"verdict", "tier", "findings": [{"severity", "file", "line", "summary"}]}.
    None when it is missing or malformed."""
    try:
        data = json.loads(text)
    except (TypeError, ValueError):
        return None
    if not isinstance(data, dict) or data.get("verdict") not in RESULT_VERDICTS or data.get("tier") not in ("low", "medium", "high"):
        return None
    findings = data.get("findings")
    if not isinstance(findings, list):
        return None
    for item in findings:
        if (not isinstance(item, dict) or item.get("severity") not in SEVERITIES or not isinstance(item.get("file"), str)
                or not isinstance(item.get("line"), int) or isinstance(item.get("line"), bool)
                or not isinstance(item.get("summary"), str) or not item["summary"].strip()):
            return None
    if data["verdict"] == "approve" and any(item["severity"] == "important" for item in findings):
        return None
    if data["verdict"] == "changes" and not any(item["severity"] == "important" for item in findings):
        return None
    return data


def record_body(kind: str, commit: str, result: dict) -> str:
    counts = {sev: sum(1 for item in result["findings"] if item["severity"] == sev) for sev in SEVERITIES}
    lines = [f"automaton-review: {kind} {commit} {result['verdict']}", f"Tier: {result['tier']}",
             f"Important: {counts['important']}, Nit: {counts['nit']}, Pre-existing: {counts['pre-existing']}", ""]
    lines += [f"- **{item['severity'].capitalize()}** `{' '.join(item['file'].split())}:{item['line']}`: {' '.join(item['summary'].split())}"
              for item in result["findings"]]
    return "\n".join(lines) + "\n"


def review_rows(tier: str, records: list[dict], head: str, needs_security: bool) -> list[tuple[str, str, str]]:
    """Rows from the records on the final commit. High tier needs both approving; other tiers need the main record,
    which covers security. The latest record of each kind counts, but a request for changes stands until a new commit:
    otherwise an author could ask for reviews of one commit until one approves (#2128)."""
    latest = {}
    for item in sorted((r for r in records if r["commit"] == head), key=lambda r: (r["verdict"] == "changes", r["at"])):
        latest[item["kind"]] = item
    rows = []
    main, sec = latest.get("main"), latest.get("security")
    if not main:
        rows.append(("WAIT", "review", f"no review/main record by {REVIEWER} on {head[:8]}"))
    elif main["verdict"] == "changes":
        rows.append(("FAIL", "review", "the main review asks for changes"))
    elif main["verdict"] != "approve":
        rows.append(("FAIL", "review", "the main approval was dismissed"))
    else:
        rows.append(("PASS", "review", f"reviewed at {head[:8]}"))
    # A security objection blocks at every tier, whether or not this change needed a security pass.
    if sec and sec["verdict"] == "changes":
        rows.append(("FAIL", "security", "the security review asks for changes"))
    elif not needs_security:
        pass
    elif tier != "high":
        ok = main and main["verdict"] == "approve"
        if ok:
            rows.append(("PASS", "security", "covered by the main review"))
        else:
            rows.append(("WAIT" if not main else "FAIL", "security", "this change needs the main review record of the final commit"))
    elif not sec:
        rows.append(("WAIT", "security", f"no review/security record by {REVIEWER} on {head[:8]}"))
    elif sec["verdict"] != "approve":
        rows.append(("FAIL", "security", "the security approval was dismissed"))
    else:
        rows.append(("PASS", "security", "separate security review recorded"))
    return rows


def how_verified(body: str) -> str:
    """The text from the "How verified" line to the next bold heading (Risk, Check after release, ...)."""
    found = re.search(r"^\W*How verified\W*:(.*?)(?=^[ \t*#>_-]*(?:Risk|How to revert|Check after release|Not in this PR|Docs|Tests)[ \t*_]*:|\Z)", body, re.I | re.M | re.S)
    return found.group(1) if found else ""


def description_row(pr: dict, body: str) -> tuple[str, str, str]:
    """Require the issue and the headings every pull request text needs."""
    missing = [part for part in ("How verified", "Risk", "How to revert", "Docs")
               if not re.search(r"^\W*" + part + r"\W*:", body, re.I | re.M)]
    if not (pr.get("closingIssuesReferences") or CLOSING.search(body) or PART_OF.search(body)):
        return ("FAIL", "description", "names no issue: write Closes #N (whole issue) or Part of #N")
    if missing:
        return ("FAIL", "description", "missing: " + ", ".join(missing))
    return ("PASS", "description", "how verified, risk, how to revert and docs are there")


def proof_row(pr: dict, body: str) -> tuple[str, str, str] | None:
    """Require the proof the changed areas call for; None when no area needs any."""
    author = ((pr.get("author") or {}).get("login") or "").lower()
    if author in ("dependabot[bot]", "app/dependabot"):
        return None
    section = how_verified(body)
    needed = {}
    for area, applies, kind in PROOF_RULES:
        if any(applies(path) for path in pr["paths"]):
            needed[area] = kind
    if not needed:
        return None
    have = {"image": bool(IMAGE.search(section)), "code": bool(FENCE.search(section))}
    lacking = [f"{area}: {PROOF_HINT[kind]}" for area, kind in needed.items() if not have[kind]]
    if not lacking:
        return ("PASS", "proof", "how verified shows the proof the changed areas need")
    if re.search(r"^\W*Proof:\s*not possible, because\s+\S", section, re.I | re.M):
        return ("WARN", "proof", "no proof (" + "; ".join(lacking) + "), excuse given; the review must judge it")
    return ("FAIL", "proof", "How verified lacks " + "; ".join(lacking)
            + ' (or a line "Proof: not possible, because ...")')


ISSUE_REF = re.compile(r"\b(?:refs?|part of|close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s+#(\d+)", re.I)
DONE_WHEN_HEADING = re.compile(r"^[ \t]*(?:#{1,6}[ \t]*)?(?:\*\*|__)?Done when[ \t]*:?(?:\*\*|__)?[ \t]*:?[ \t]*$", re.I)
ANY_HEADING = re.compile(r"^[ \t]*(?:#{1,6}[ \t]+\S|(?:\*\*|__)[A-Za-z][A-Za-z ]*:?(?:\*\*|__)[ \t]*:?[ \t]*$)")
BULLET_LINE = re.compile(r"^[ \t]*(?:[-*]|\d+\.)[ \t]+(?:\[[ xX]\][ \t]+)?\S")


def issue_refs(body: str) -> list[str]:
    """Issue numbers referenced with Refs #N or Part of #N, deduplicated in order."""
    return list(dict.fromkeys(ISSUE_REF.findall(body or "")))


def done_when_items(issue_body: str) -> list[str]:
    """Extract the Done when items from an issue body (bullet lines, or one item for plain text)."""
    lines = (issue_body or "").replace("\r\n", "\n").splitlines()
    in_section = False
    section_lines = []
    for line in lines:
        if not in_section:
            if DONE_WHEN_HEADING.match(line):
                in_section = True
        else:
            if ANY_HEADING.match(line):
                break
            section_lines.append(line)
    if not section_lines:
        return []
    bullets = [line.strip() for line in section_lines if BULLET_LINE.match(line)]
    if bullets:
        return bullets
    text = "\n".join(section_lines).strip()
    return [text] if text else []


def done_when_row(pr: dict, body: str) -> tuple[str, str, str] | None:
    """Warn when How verified has fewer proof lines than the referenced issue's Done when items."""
    author = ((pr.get("author") or {}).get("login") or "").lower()
    if author in ("dependabot[bot]", "app/dependabot"):
        return None
    items = pr.get("done_when") or []
    if not items:
        return None
    section = FENCE.sub("", how_verified(body))
    proof_lines = [line for line in section.splitlines() if BULLET_LINE.match(line)]
    if len(proof_lines) >= len(items):
        return ("PASS", "done-when", f"{len(proof_lines)} proof line(s) for {len(items)} Done when item(s)")
    return ("WARN", "done-when",
            f"{len(proof_lines)} proof line(s) under How verified for {len(items)} Done when item(s); "
            "add one proof line per Done when item")


LESSON_CODE = re.compile(r"^(?:\.agents/tools/|\.github/workflows/|scripts/)|(?:^|/)test_[^/]*\.py$|\.test\.[jt]sx?$|Tests?\.cs$|(?:^|/)test[\w-]*\.sh$")


def lesson_row(pr: dict) -> tuple[str, str, str] | None:
    """FAIL when the PR closes a lesson issue but changes no gate: nothing under .agents/tools, workflows, scripts or a test."""
    lessons = pr.get("closing_lessons") or []
    if not lessons or any(LESSON_CODE.search(path) for path in pr["paths"]):
        return None
    return ("FAIL", "lesson", "closes lesson " + ", ".join(f"#{n}" for n in lessons) + " but changes no gate: add or change a file under "
            ".agents/tools/, .github/workflows/, scripts/ or a test file, or use Part of #N")


def hold_row(pr: dict) -> tuple[str, str, str] | None:
    """FAIL while the PR, or an issue it references, is labelled hold; the reason is that item's latest hold comment."""
    held = pr.get("holds") or []
    if not held:
        return None
    return ("FAIL", "hold", "on hold: " + "; ".join(f"{h['ref']}: {h['reason']}" for h in held))


def hold_reason(comments: list[dict]) -> str:
    """The latest comment that mentions hold, else the latest comment, else a note that none was written."""
    texts = [(c.get("body") or "").strip() for c in comments or []]
    texts = [t for t in texts if t]
    on_hold = [t for t in texts if re.search(r"\bhold\b", t, re.I)]
    pick = (on_hold or texts or ["no reason written; ask the owner"])[-1]
    return " ".join(pick.split())[:300]


def full_scan_row(pr: dict, body: str) -> tuple[str, str, str] | None:
    """A change to the full scan needs a passing scan of this commit, full or short (#2442), and cannot close its issue without one (#2306)."""
    if not any(FULL_SCAN_PATHS.search(path) for path in pr["paths"]):
        return None
    head = pr["headRefOid"]
    if not any(head in run.get("display_title", "") and run.get("conclusion") == "success" for run in pr.get("scan_runs", [])):
        return "FAIL", "full-scan", f"the scan changed; run Security full scan (mode short is enough) with scripts_ref set to the full commit sha and pass it on {head[:8]} first"
    if CLOSING.search(body):
        return "FAIL", "full-scan", "a scan change says Part of #N; close the issue after a Security full scan on main shows the findings"
    return "PASS", "full-scan", f"Security scan passed on {head[:8]}"


def check(pr: dict, patterns: list[str], security: list[str] = (), skip_ci: bool = False) -> tuple[str, list[tuple[str, str, str]]]:
    """Return the tier and (result, name, detail) rows; result is PASS, FAIL, WAIT (a review record is still missing) or WARN."""
    rows = []
    hold = hold_row(pr)
    if hold:
        rows.append(hold)
    lesson = lesson_row(pr)
    if lesson:
        rows.append(lesson)
    state = pr.get("mergeable")
    if state == "CONFLICTING":
        rows.append(("FAIL", "mergeable", "the pull request conflicts with main (GitHub reports CONFLICTING)"))
    elif state == "UNKNOWN":
        rows.append(("WAIT", "mergeable", "GitHub is still checking whether the pull request merges (UNKNOWN)"))
    head = pr["headRefOid"]
    paths = pr["paths"]
    # Reviews are records the finish script posts as REVIEWER; free text does not count (#2119).
    author = login_of(pr)
    reviews = pr.get("reviews", [])
    records = [r for r in (read_record(item, author) for item in reviews) if r]
    # An edit can hide an objection or a raised tier, so an edited REVIEWER review is never just skipped.
    edited = [item for item in reviews if login_of(item) == REVIEWER and is_edited(item)]
    if any((item.get("commit") or {}).get("oid") == head for item in edited):
        rows.append(("FAIL", "edited", f"a review by {REVIEWER} on {head[:8]} was edited; push a new commit and review again"))

    # A tier a reviewer raised stays raised: a later, shorter review cannot lower it.
    tier = path_tier(paths, patterns)
    big = removal(pr.get("files", []))
    raised = {item["tier"] for item in records}
    if "high" in raised or edited:  # an edited review's tier cannot be trusted
        tier = "high"
    elif "medium" in raised and tier == "low":
        tier = "medium"

    second_review = tier == "high"  # a large removal is high for the report, but one review is enough
    if big:
        tier = "high"

    # The gate's own check never counts: it would otherwise wait for itself, or for its own old failures.
    newest = {}  # the latest run per name and workflow: a rerun replaces its own result, never that of another workflow
    for item in pr.get("checks", []):
        key = (item.get("started_at") or "", item.get("id") or 0)
        name = item.get("name") or item.get("context")
        source = (name, item.get("workflow"))
        if name != "merge-gate" and (source not in newest or key >= newest[source][0]):
            newest[source] = (key, item)
    checks = [item for _, item in newest.values()]
    not_green = [item.get("name") or item.get("context") or "?" for item in checks
                 if (item.get("conclusion") or item.get("state") or "PENDING") not in GREEN]
    required = pr.get("required_checks")
    started = {name for name, workflow in newest if workflow in pr.get("base_workflows", ())}
    absent = [name for name in required or [] if name not in started and name != "merge-gate"]
    missing = [name for name in absent if name not in {found for found, _ in newest}]
    foreign = [name for name in absent if name not in missing]
    if skip_ci:
        rows.append(("PASS", "ci", "not evaluated here; branch protection requires the other checks"))
    elif not checks:
        rows.append(("FAIL", "ci", "no checks on the final commit yet; an empty list is not a pass"))
    elif required is None:
        rows.append(("FAIL", "ci", "could not read which checks the base branch requires"))
    elif not_green or absent:
        parts = [f"{label}: " + ", ".join(names) for label, names in (
            ("not green", not_green), ("required but not started", missing),
            ("required but not from a workflow file of the base branch", foreign)) if names]
        rows.append(("FAIL", "ci", "; ".join(parts)))
    else:
        rows.append(("PASS", "ci", f"{len(checks)} checks green"))

    needs_security = second_review or any(matches(path, pattern) for path in paths for pattern in security)
    rows += review_rows("medium" if big and not second_review else tier, records, head, needs_security)

    if big:
        rows.append(("PASS", "removal", big + "; high tier"))

    body = pr.get("body") or ""
    rows.append(description_row(pr, body))

    proof = proof_row(pr, body)
    if proof:
        rows.append(proof)

    scan = full_scan_row(pr, body)
    if scan:
        rows.append(scan)

    done_when = done_when_row(pr, body)
    if done_when:
        rows.append(done_when)

    code = [path for path in paths if path.startswith("src/") and not path.endswith(".md")]
    tests = [path for path in code if "/UnitTests/" in path or re.search(r"\.(test|spec)\.[jt]s$", path)]
    if code and not tests:
        rows.append(("WARN", "tests", "code changed but no test file is in the diff; the review must say why"))

    pushed = max((item.get("committedDate") or "" for item in pr.get("commits", [])), default="")
    late = [item for item in pr.get("comments", []) if (item.get("createdAt") or "") > pushed]
    if late:
        rows.append(("WARN", "comments", f"{len(late)} comment(s) newer than the last commit; read them before merging"))
    return tier, rows


def gh(*args: str) -> str:
    return subprocess.run(["gh", *args], check=True, capture_output=True, text=True, encoding="utf-8").stdout


REVIEWS_QUERY = """query($owner: String!, $repo: String!, $number: Int!, $endCursor: String) {
  repository(owner: $owner, name: $repo) { pullRequest(number: $number) { reviews(first: 100, after: $endCursor) {
    nodes { author { login } body state submittedAt lastEditedAt includesCreatedEdit commit { oid } }
    pageInfo { hasNextPage endCursor } } } } }"""


def fetch_reviews(number: int, repo: str | None) -> list[dict]:
    owner, name = repo.split("/")[-2:] if repo else ("{owner}", "{repo}")
    out = gh("api", "graphql", "--paginate", "-F", f"owner={owner}", "-F", f"repo={name}", "-F", f"number={number}",
             "-f", f"query={REVIEWS_QUERY}", "-q", ".data.repository.pullRequest.reviews.nodes[]")
    return [json.loads(line) for line in out.splitlines() if line.strip()]


def fetch_required_checks(slug: str, base: str) -> list[str] | None:
    """Names of the checks the base branch's rules require; None when the rules cannot be read."""
    try:
        rules = json.loads(gh("api", f"repos/{slug}/rules/branches/{quote(base, safe='')}?per_page=100"))
        if not isinstance(rules, list):
            return None
        return sorted({item["context"] for rule in rules if rule["type"] == "required_status_checks"
                       for item in rule["parameters"]["required_status_checks"]})
    except (subprocess.CalledProcessError, ValueError, KeyError, TypeError):
        return None


def fetch_workflows(slug: str, head: str, base: str) -> tuple[dict, set[str]]:
    """The workflow file behind each check suite of the commit, and the workflow files the base branch has."""
    try:
        runs = json.loads(gh("api", f"repos/{slug}/actions/runs?head_sha={head}&per_page=100"))["workflow_runs"]
        files = json.loads(gh("api", f"repos/{slug}/contents/.github/workflows?ref={quote(base, safe='')}"))
        return {run["check_suite_id"]: run["path"] for run in runs}, {item["path"] for item in files}
    except (subprocess.CalledProcessError, ValueError, KeyError, TypeError):
        return {}, set()  # no check has a known source, so every required one counts as missing


def record(args: list[str]) -> int:
    """--record main|security --result <file> --commit <sha> [--repo owner/name] <pr>: validate and post a review record."""
    def take(flag: str) -> str:
        at = args.index(flag)
        value = args[at + 1] if at + 1 < len(args) else ""
        del args[at:at + 2]
        return value
    kind, result_file, commit = take("--record"), take("--result"), take("--commit")
    repo = ["--repo", take("--repo")] if "--repo" in args else []
    if kind not in ("main", "security") or not re.fullmatch(r"[0-9a-f]{40}", commit) or len(args) != 1:
        print(__doc__)
        return 2
    try:
        result = parse_result(Path(result_file).read_text(encoding="utf-8"))
    except OSError:
        result = None
    if not result:
        print(f"review result {result_file} is missing or malformed; not recorded")
        return 3
    pr = json.loads(gh("pr", "view", args[0], "--json", "author,number", *repo))
    author = pr["author"]["login"]
    if author == REVIEWER:
        print(f"{REVIEWER} opened this PR; its reviews cannot count")
        return 2
    token = subprocess.run(["gh", "auth", "token", "-u", REVIEWER], check=True, capture_output=True, text=True).stdout.strip()
    env = {**os.environ, "GH_TOKEN": token}
    slug = repo[1] if repo else "{owner}/{repo}"
    event = "APPROVE" if result["verdict"] == "approve" else "REQUEST_CHANGES"
    review = {"commit_id": commit, "event": event, "body": record_body(kind, commit, result)}
    subprocess.run(["gh", "api", "-X", "POST", f"repos/{slug}/pulls/{pr['number']}/reviews", "--input", "-"],
                   input=json.dumps(review), text=True, check=True, env=env, stdout=subprocess.DEVNULL)
    print(f"recorded review/{kind} {result['verdict']} for {commit[:8]}")
    return 0


def main() -> int:
    args = sys.argv[1:]
    if "--record" in args:
        return record(args)
    repo = []
    merge = "--merge" in args
    skip_ci = "--skip-ci" in args
    if merge and skip_ci:
        print("--skip-ci cannot be combined with --merge")
        return 2
    args = [arg for arg in args if arg not in ("--merge", "--skip-ci")]
    if "--repo" in args:
        at = args.index("--repo")
        repo, args = args[at:at + 2], args[:at] + args[at + 2:]
    if len(args) != 1:
        print(__doc__)
        return 2
    fields = "number,labels,mergeable,headRefOid,closingIssuesReferences,baseRefName,author,body,comments,commits"
    pr = json.loads(gh("pr", "view", args[0], "--json", fields, *repo))
    slug = repo[1] if repo else "{owner}/{repo}"
    pr["reviews"] = fetch_reviews(pr["number"], repo[1] if repo else None)
    # GitHub's own latest result per check (filter=latest): an older failed run of a check that passed since is gone.
    pr["checks"] = json.loads(gh("api", f"repos/{slug}/commits/{pr['headRefOid']}/check-runs?filter=latest&per_page=100"))["check_runs"]
    for item in pr["checks"]:
        item["conclusion"] = (item.get("conclusion") or "").upper()
    pr["required_checks"] = None if skip_ci else fetch_required_checks(slug, pr["baseRefName"])
    if not skip_ci:
        sources, pr["base_workflows"] = fetch_workflows(slug, pr["headRefOid"], pr["baseRefName"])
        for item in pr["checks"]:
            item["workflow"] = sources.get((item.get("check_suite") or {}).get("id"))
    # Every changed file, with the old path of a rename: a file moved out of a protected folder still counts.
    rows = gh("api", "--paginate", f"repos/{slug}/pulls/{pr['number']}/files?per_page=100",
              "-q", '.[] | [.filename, (.previous_filename // ""), .status, .deletions] | @tsv')
    pr["files"], pr["paths"] = [], []
    for row in rows.splitlines():
        name, old, status, deletions = row.split("\t")
        pr["files"].append({"path": name, "status": status, "deletions": int(deletions)})
        pr["paths"] += [name] + ([old] if old else [])
    pr["scan_runs"] = []
    # Only a scan change needs the runs; a repository without the workflow (automaton-apps) answers 404.
    if any(FULL_SCAN_PATHS.search(path) for path in pr["paths"]):
        try:
            pr["scan_runs"] = json.loads(gh("api", f"repos/{slug}/actions/workflows/security-full-scan.yml/runs?status=success&per_page=50")).get("workflow_runs", [])
        except subprocess.CalledProcessError:
            pass
    pr["holds"] = []

    def note_hold(ref: str, number, labels) -> None:
        if any((label.get("name") if isinstance(label, dict) else label) == "hold" for label in labels or []):
            try:
                comments = json.loads(gh("api", f"repos/{slug}/issues/{number}/comments?per_page=100"))
            except subprocess.CalledProcessError:
                comments = []
            pr["holds"].append({"ref": ref, "reason": hold_reason(comments)})

    note_hold(f"PR #{pr['number']}", pr["number"], pr.get("labels"))
    pr["done_when"] = []
    pr["closing_lessons"] = []
    closing = {c["number"] for c in pr.get("closingIssuesReferences") or []} | {int(n) for n in CLOSING_NUM.findall(pr.get("body") or "")}
    for issue_num in sorted(closing)[:10]:
        try:
            labels = json.loads(gh("api", f"repos/{slug}/issues/{issue_num}")).get("labels") or []
        except subprocess.CalledProcessError:
            continue
        if any(label.get("name") == "lesson" for label in labels):
            pr["closing_lessons"].append(issue_num)
    for issue_num in issue_refs(pr.get("body") or "")[:5]:
        try:
            issue = json.loads(gh("api", f"repos/{slug}/issues/{issue_num}"))
        except subprocess.CalledProcessError:
            continue
        if "pull_request" not in issue:
            note_hold(f"issue #{issue_num}", issue_num, issue.get("labels"))
            pr["done_when"].extend(done_when_items(issue.get("body") or ""))
    # The owner's paths come from the base branch, so a pull request cannot shorten its own list.
    try:
        owners = gh("api", f"repos/{slug}/contents/.github/CODEOWNERS?ref={pr['baseRefName']}",
                    "-H", "Accept: application/vnd.github.raw")
    except subprocess.CalledProcessError:
        # Fail closed: without the base branch's list every path would look medium.
        print(f"FAIL  tier: could not read .github/CODEOWNERS from {pr['baseRefName']}")
        print(f"MERGE GATE: FAIL (tier unknown, PR {args[0]})")
        return 1
    tier, rows = check(pr, owner_patterns(owners), security_patterns(owners), skip_ci)
    for result, name, detail in rows:
        print(f"{result}  {name}: {detail}")
    failed = any(result == "FAIL" for result, _, _ in rows)
    waiting = any(result == "WAIT" for result, _, _ in rows)
    verdict = "FAIL" if failed else "WAITING FOR REVIEW" if waiting else "PASS"
    print(f"MERGE GATE: {verdict} (tier {tier}, PR {args[0]})")
    if failed:
        return 1
    if waiting:
        return EXIT_WAITING
    if merge:
        # Merge exactly the commit the gate checked, so a push after the check cannot slip in.
        merged = subprocess.run(["gh", "pr", "merge", args[0], "--squash", "--delete-branch",
                                 "--match-head-commit", pr["headRefOid"], *repo], capture_output=True, text=True, encoding="utf-8")
        if merged.returncode:
            reason = " ".join((merged.stderr or merged.stdout).split()) or f"gh exited with {merged.returncode}"
            print(f"MERGE REFUSED PR {args[0]}: {reason}")
            return 1
        print(f"MERGED PR {args[0]}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
