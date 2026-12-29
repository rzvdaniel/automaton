#!/usr/bin/env python3
"""Create/pin the "Release X.Y.Z" issue and post one verification summary comment (issue #1889).

Usage:
  python3 .agents/tools/release-summary.py --version <X.Y.Z|server-vX.Y.Z>
      [--repo owner/name] [--board owner/num] [--verify-outcome success|failure|...]
      [--run-url URL] [--dry-run] [--summary-file PATH]
"""
import argparse
import json
import os
import re
import subprocess
import sys

SEMVER_TAG = re.compile(r"^server-v(\d+)\.(\d+)\.(\d+)$")
TITLE_ISSUE_NUM = re.compile(r"\(#(\d+)\)")
PR_SUBJECT_NUM = re.compile(r"\(#(\d+)\)\s*$")
VERSION_RE = re.compile(r"^\d+\.\d+\.\d+(?:[.-][A-Za-z0-9.-]+)?$")
MARKER_PREFIX = "<!-- release-summary:"
PINNED_QUERY = """query($o:String!,$r:String!){repository(owner:$o,name:$r){pinnedIssues(first:10){nodes{issue{number title state url author{login}}}}}}"""


TRUSTED_LOGINS = {"rzvdaniel", "rzvdaniel-bot"}
TRUSTED_ASSOCIATIONS = {"OWNER", "MEMBER", "COLLABORATOR"}


def run_cmd(cmd: list[str]) -> str:
    """Run a command and return stdout, raising RuntimeError with concise stderr on failure."""
    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8")
    if proc.returncode != 0:
        detail = (proc.stderr or proc.stdout or "").strip()[:300]
        raise RuntimeError(f"{' '.join(cmd[:4])} failed: {detail}")
    return proc.stdout


def parse_semver_tag(tag: str) -> tuple[int, int, int] | None:
    m = SEMVER_TAG.match(tag or "")
    return (int(m.group(1)), int(m.group(2)), int(m.group(3))) if m else None


def referenced_issues(pr: dict, repo: str) -> set[int]:
    """Extract issue numbers referenced by a PR's title (#N) or body (Refs/Part of/Closes/Fixes #N)."""
    found: set[int] = set()
    title = pr.get("title") or ""
    for m in TITLE_ISSUE_NUM.finditer(title):
        found.add(int(m.group(1)))
    body = pr.get("body") or ""
    escaped = re.escape(repo)
    item = rf"(?:{escaped})?#(\d+)"
    for run in re.finditer(rf"\b(?:Refs|Part of|Closes|Fixes|Resolves)\s+(?:{escaped})?#\d+(?:\s*(?:,\s*(?:and\s+|&\s*)?|and\s+|&\s*)(?:{escaped})?#\d+)*", body, re.I):
        for m in re.finditer(item, run.group(0), re.I):
            found.add(int(m.group(1)))
    return found


def _is_trusted_author(login: str | None, association: str | None) -> bool:
    return (login or "") in TRUSTED_LOGINS or (association or "") in TRUSTED_ASSOCIATIONS


class SummaryClient:
    """GitHub CLI client for issue, comment, artifact, and pin operations."""

    def __init__(self, gh_bin: str = "gh"):
        self.gh_bin = gh_bin

    def api(self, path: str) -> object:
        return json.loads(run_cmd([self.gh_bin, "api", path]) or "null")

    def api_method(self, method: str, path: str, data: dict | None = None) -> object:
        cmd = [self.gh_bin, "api", "-X", method, path]
        if data is not None:
            proc = subprocess.run(
                [*cmd, "--input", "-"],
                input=json.dumps(data),
                capture_output=True,
                text=True,
                encoding="utf-8",
            )
        else:
            proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8")
        if proc.returncode != 0:
            detail = (proc.stderr or proc.stdout or "").strip()[:300]
            raise RuntimeError(f"gh api {method} {path} failed: {detail}")
        return json.loads(proc.stdout) if proc.stdout.strip() else None

    def graphql(self, query: str, **variables: str) -> dict:
        cmd = [self.gh_bin, "api", "graphql", "-f", f"query={query}"]
        for k, v in variables.items():
            cmd += ["-f", f"{k}={v}"]
        return json.loads(run_cmd(cmd) or "{}")

    def search_merged_prs(self, repo: str, number: int) -> list[dict]:
        q = f'repo:{repo} is:pr is:merged "#{number}"'
        resp = self.api("search/issues?q=" + _url_quote(q) + "&per_page=50")
        out = []
        for item in (resp or {}).get("items", []):
            pr = self.api(f"repos/{repo}/pulls/{item['number']}")
            if pr:
                out.append(pr)
        return out

    def find_issue_by_title(self, repo: str, title: str) -> dict | None:
        owner, name = repo.split("/", 1)
        try:
            pinned_data = self.graphql(PINNED_QUERY, o=owner, r=name)
            pinned_nodes = (
                pinned_data.get("data", {})
                .get("repository", {})
                .get("pinnedIssues", {})
                .get("nodes", [])
            )
            for node in pinned_nodes:
                pi = (node or {}).get("issue") or {}
                if pi.get("title") != title:
                    continue
                author_login = (pi.get("author") or {}).get("login")
                if _is_trusted_author(author_login, None):
                    return pi
        except RuntimeError:
            pass

        for login in sorted(TRUSTED_LOGINS):
            out = run_cmd([
                self.gh_bin, "issue", "list", "-R", repo, "--state", "all",
                "--author", login,
                "--search", f'"{title}" in:title', "--limit", "20",
                "--json", "number,title,state,url,author",
            ])
            for item in json.loads(out or "[]"):
                if item.get("title") != title:
                    continue
                author_login = (item.get("author") or {}).get("login")
                if _is_trusted_author(author_login, None):
                    return item
        return None

    def create_issue(self, repo: str, title: str, body: str) -> dict:
        url = run_cmd([self.gh_bin, "issue", "create", "-R", repo, "--title", title, "--body", body]).strip()
        number = int(url.rstrip("/").rsplit("/", 1)[-1])
        return {"number": number, "title": title, "state": "OPEN", "url": url}

    def reopen_issue(self, repo: str, number: int) -> None:
        run_cmd([self.gh_bin, "issue", "reopen", str(number), "-R", repo])

    def pin_issue(self, repo: str, number: int) -> None:
        run_cmd([self.gh_bin, "issue", "pin", str(number), "-R", repo])

    def unpin_issue(self, repo: str, number: int) -> None:
        run_cmd([self.gh_bin, "issue", "unpin", str(number), "-R", repo])

    def list_comments(self, repo: str, number: int) -> list[dict]:
        return self.api(f"repos/{repo}/issues/{number}/comments?per_page=100") or []

    def post_comment(self, repo: str, number: int, body: str) -> dict:
        return self.api_method("POST", f"repos/{repo}/issues/{number}/comments", {"body": body})

    def update_comment(self, repo: str, comment_id: int, body: str) -> dict:
        return self.api_method("PATCH", f"repos/{repo}/issues/comments/{comment_id}", {"body": body})


def _url_quote(value: str) -> str:
    from urllib.parse import quote
    return quote(value, safe="")


def normalize_version(raw: str) -> tuple[str, str]:
    """Return (clean_version, release_tag) from 'X.Y.Z' or 'server-vX.Y.Z'."""
    clean = (raw or "").strip()
    if clean.startswith("server-v"):
        clean = clean[len("server-v"):]
    if not VERSION_RE.match(clean):
        raise ValueError(f"Unsupported version format: {raw!r}")
    return clean, f"server-v{clean}"


def resolve_tag_sha(client: SummaryClient, repo: str, tag: str) -> str | None:
    """Resolve tag to its commit SHA, dereferencing annotated tags when needed."""
    try:
        ref = client.api(f"repos/{repo}/git/ref/tags/{tag}")
    except RuntimeError:
        return None
    obj = (ref or {}).get("object") or {}
    sha = obj.get("sha")
    if obj.get("type") == "tag" and sha:
        tag_obj = client.api(f"repos/{repo}/git/tags/{sha}")
        return ((tag_obj or {}).get("object") or {}).get("sha")
    return sha


def is_contained(client: SummaryClient, repo: str, tag: str, sha: str, cache: dict[str, bool | None]) -> bool | None:
    """Return True if commit sha is an ancestor of (or equal to) tag."""
    if sha in cache:
        return cache[sha]
    try:
        status = (client.api(f"repos/{repo}/compare/{tag}...{sha}?per_page=1") or {}).get("status")
        res = status in ("behind", "identical")
    except RuntimeError:
        res = None
    cache[sha] = res
    return res


def has_proof_artifact(client: SummaryClient, repo: str, number: int) -> bool:
    """Return True if the issue has a `proof` artifact attached."""
    try:
        items = client.api(f"repos/{repo}/issues/{number}/artifacts?per_page=20") or []
    except RuntimeError:
        return False
    return any(isinstance(i, dict) and i.get("name") == "proof" for i in items)


def label_predates(client: SummaryClient, repo: str, number: int, label: str, merged_at: str) -> bool:
    """True when the label was last set before this release's PR merged: a result of an earlier round (#2317)."""
    try:
        events = client.api(f"repos/{repo}/issues/{number}/events?per_page=100") or []
    except RuntimeError:
        return False
    times = [e.get("created_at") or "" for e in events if e.get("event") == "labeled" and (e.get("label") or {}).get("name") == label]
    return bool(times and merged_at and max(times) < merged_at)


def install_check_state(run: dict) -> tuple[str, str] | None:
    url = run.get("html_url") or ""
    if (run.get("status") or "").lower() != "completed":
        return ("in progress", url)
    conclusion = (run.get("conclusion") or "").lower()
    if conclusion == "success":
        return ("passed", url)
    if conclusion == "skipped":
        return None
    return (conclusion or "failed", url)


def inspect_install_checks(client: SummaryClient, repo: str, tag_sha: str | None, version: str = "") -> dict[str, tuple[str, str] | None]:
    """Newest quick and full release-install-check.yml run of the release; None for a depth that has not run.

    Run titles read "Release install check <version|latest> <depth>"; older runs have no depth and count as quick.
    A full run belongs to the release by version, so one dispatched from a later commit than the tag still shows.
    """
    result: dict[str, tuple[str, str] | None] = {"quick": None, "full": None}
    runs = (client.api(f"repos/{repo}/actions/workflows/release-install-check.yml/runs?per_page=50") or {}).get("workflow_runs", [])
    for depth in ("quick", "full"):
        for run in runs:
            words = (run.get("display_title") or run.get("name") or "").split()
            run_depth = "full" if words[-1:] == ["full"] else "quick"
            same_version = bool(version) and len(words) >= 2 and words[-2] == version
            if run_depth == depth and (tag_sha and run.get("head_sha") == tag_sha or same_version):
                result[depth] = install_check_state(run)
                if result[depth]:
                    break
    return result


def find_previous_release_tag(client: SummaryClient, repo: str, target_tag: str) -> str | None:
    """Return the highest published server-v* release tag strictly older than target_tag."""
    target_ver = parse_semver_tag(target_tag)
    if not target_ver:
        return None
    releases = client.api(f"repos/{repo}/releases?per_page=50") or []
    candidates: list[tuple[tuple[int, int, int], str]] = []
    for rel in releases:
        if rel.get("draft") or rel.get("prerelease"):
            continue
        tag = rel.get("tag_name") or ""
        ver = parse_semver_tag(tag)
        if ver and ver < target_ver:
            candidates.append((ver, tag))
    return max(candidates, key=lambda pair: pair[0])[1] if candidates else None


def collect_release_status(
    client: SummaryClient,
    repo: str,
    board: str,
    version: str,
    verify_outcome: str = "success",
    run_url: str = "",
    limit_resets: str = "",
    full_override: tuple[str, str] | None = None,
) -> dict:
    """Gather verification outcomes for all issues shipped in this release (from commits/PRs since the previous tag)."""
    clean, tag = normalize_version(version)
    tag_sha = resolve_tag_sha(client, repo, tag)
    prev_tag = find_previous_release_tag(client, repo, tag)

    release_prs: dict[int, dict] = {}
    if prev_tag:
        compare = client.api(f"repos/{repo}/compare/{prev_tag}...{tag}") or {}
        commits = compare.get("commits", [])
        commit_shas = {c["sha"] for c in commits if c.get("sha")}
        commit_pr_nums: set[int] = set()
        for c in commits:
            subj = ((c.get("commit") or {}).get("message") or "").splitlines()[0]
            m = PR_SUBJECT_NUM.search(subj)
            if m:
                commit_pr_nums.add(int(m.group(1)))

        recent_prs = client.api(f"repos/{repo}/pulls?state=closed&base=main&sort=updated&direction=desc&per_page=100") or []
        for pr in recent_prs:
            if not pr.get("merged_at"):
                continue
            pr_num = pr.get("number")
            if pr.get("merge_commit_sha") in commit_shas or pr_num in commit_pr_nums:
                release_prs[pr_num] = pr

        for pr_num in sorted(commit_pr_nums - set(release_prs)):
            try:
                pr = client.api(f"repos/{repo}/pulls/{pr_num}")
                if pr and pr.get("merged_at"):
                    release_prs[pr_num] = pr
            except RuntimeError:
                pass

    issue_nums: set[int] = set()
    merged_at: dict[int, str] = {}
    for pr in release_prs.values():
        for n in referenced_issues(pr, repo):
            issue_nums.add(n)
            merged_at[n] = max(merged_at.get(n, ""), pr.get("merged_at") or "")

    verified: list[dict] = []
    verified_env_gap: list[dict] = []
    verified_partial: list[dict] = []
    failed: list[dict] = []
    prod_harm: list[dict] = []
    not_spot_checked: list[dict] = []

    for num in sorted(issue_nums):
        try:
            issue = client.api(f"repos/{repo}/issues/{num}") or {}
        except RuntimeError:
            continue
        if issue.get("pull_request"):
            continue
        labels = {lbl["name"] for lbl in issue.get("labels", [])}
        issue_url = issue.get("html_url") or f"https://github.com/{repo}/issues/{num}"
        title = issue.get("title") or ""
        has_proof = has_proof_artifact(client, repo, num)
        entry = {"number": num, "title": title, "url": issue_url, "has_proof": has_proof}
        if "prod-harm" in labels:
            prod_harm.append(dict(entry))
        if "verification-failed" in labels and label_predates(client, repo, num, "verification-failed", merged_at.get(num, "")):
            labels.discard("verification-failed")
        if "verification-failed" in labels:
            entry["reason"] = "verification-failed"
            failed.append(entry)
        elif "verified-partial" in labels:
            verified_partial.append(entry)
        elif "verified-env-gap" in labels:
            verified_env_gap.append(entry)
        elif "verified" in labels:
            verified.append(entry)
        else:
            not_spot_checked.append(entry)

    install_checks = inspect_install_checks(client, repo, tag_sha, clean)
    if full_override:
        install_checks["full"] = full_override
    install_check = install_checks["quick"]
    blockers: list[str] = []
    if limit_resets:
        blockers.append(f"verification waiting for the usage limit, resets {limit_resets}; then start Verify release by hand")
    elif verify_outcome and verify_outcome != "success":
        blockers.append(f"verification run {verify_outcome}")
    if prod_harm:
        blockers.append(f"{len(prod_harm)} prod-harm")
    if install_check and install_check[0] not in ("passed", "in progress"):
        blockers.append(f"install check {install_check[0]}")

    ready = not blockers
    return {
        "version": clean,
        "tag": tag,
        "previous_tag": prev_tag,
        "ready": ready,
        "ready_reason": "" if ready else "; ".join(blockers),
        "verified": verified,
        "verified_env_gap": verified_env_gap,
        "verified_partial": verified_partial,
        "failed": failed,
        "prod_harm": prod_harm,
        "not_spot_checked": not_spot_checked,
        "skipped": [],
        "install_check": install_check,
        "full_install_check": install_checks["full"],
        "verify_outcome": verify_outcome,
        "run_url": run_url,
    }


def format_issue_line(entry: dict, include_reason: bool = False) -> str:
    proof = f" — [proof]({entry['url']})" if entry.get("has_proof") else ""
    reason = f" ({entry['reason']})" if include_reason and entry.get("reason") else ""
    return f"- [#{entry['number']}]({entry['url']}) {entry['title']}{reason}{proof}"


def full_check_suffix(summary: dict) -> str:
    full = summary.get("full_install_check")
    return f" (full check {full[0]})" if full and full[0] not in ("passed", "in progress") else ""


def install_check_lines(summary: dict) -> list[str]:
    lines = []
    for label, key in (("Install check (quick)", "install_check"), ("Install check (full)", "full_install_check")):
        ic_status, ic_url = summary.get(key) or ("not run", "")
        ic_text = f"[{ic_status}]({ic_url})" if ic_url else ic_status
        lines.append(f"- **{label}:** {ic_text}")
    return lines


def refresh_install_check_in_body(body: str, summary: dict) -> str:
    """Rewrite only the install check lines and the full-check note of a posted summary, keeping the rest."""
    out: list[str] = []
    inserted = False
    for line in body.splitlines():
        if line.startswith("- **Install check"):
            if not inserted:
                out += install_check_lines(summary)
                inserted = True
            continue
        if line.startswith("**ready to deploy: yes"):
            line = re.sub(r" \(full check [^)]*\)", "", line.rstrip("*")) + full_check_suffix(summary) + "**"
        out.append(line)
    return "\n".join(out) + "\n"


def update_install_check(client: SummaryClient, repo: str, board: str, version: str, dry_run: bool = False, full_override: tuple[str, str] | None = None) -> bool:
    """Refresh the posted summary after a full check finishes; False when no summary was posted yet."""
    summary = collect_release_status(client, repo, board, version, full_override=full_override)
    issue = client.find_issue_by_title(repo, f"Release {summary['version']}")
    if not issue:
        return False
    marker = f"{MARKER_PREFIX} {summary['version']} -->"
    existing = next(
        (c for c in client.list_comments(repo, issue["number"])
         if (c.get("body") or "").startswith(marker) and _is_trusted_author((c.get("user") or {}).get("login"), c.get("author_association"))),
        None,
    )
    if not existing:
        return False
    if not dry_run:
        client.update_comment(repo, existing["id"], refresh_install_check_in_body(existing["body"], summary))
    return True


def render_summary_comment(summary: dict, repo: str) -> str:
    """Render the Markdown summary comment posted on the pinned Release X.Y.Z issue."""
    ver = summary["version"]
    marker = f"{MARKER_PREFIX} {ver} -->"
    if summary["ready"]:
        deploy_line = "ready to deploy: yes"
        unverified = sorted({e["number"] for e in summary["failed"] + summary["verified_partial"]})
        if unverified:
            deploy_line += f" (not verified: {', '.join('#' + str(n) for n in unverified)})"
        deploy_line += full_check_suffix(summary)
    else:
        deploy_line = f"ready to deploy: no ({summary['ready_reason']})"
    lines = [
        marker,
        f"## Release {ver} verification summary",
        "",
        f"**{deploy_line}**",
        "",
        f"### verified ({len(summary['verified'])})",
    ]
    lines += [format_issue_line(e) for e in summary["verified"]] or ["- none"]
    if summary.get("verified_env_gap"):
        lines += ["", f"### verified-env-gap ({len(summary['verified_env_gap'])})"]
        lines += [format_issue_line(e) for e in summary["verified_env_gap"]]
    lines += ["", f"### verified-partial ({len(summary['verified_partial'])})"]
    lines += [format_issue_line(e) for e in summary["verified_partial"]] or ["- none"]
    lines += ["", f"### failed ({len(summary['failed'])})"]
    lines += [format_issue_line(e, include_reason=True) for e in summary["failed"]] or ["- none"]
    lines += ["", f"### prod-harm ({len(summary['prod_harm'])})"]
    lines += [format_issue_line(e) for e in summary["prod_harm"]] or ["- none"]
    if summary.get("not_spot_checked"):
        lines += ["", f"### not spot-checked ({len(summary['not_spot_checked'])})"]
        lines += [format_issue_line(e) for e in summary["not_spot_checked"]]
    if summary["skipped"]:
        lines += ["", f"### skipped ({len(summary['skipped'])})"]
        for s in summary["skipped"]:
            prefix = f"#{s['number']}" if s["repo"] == repo else f"{s['repo']}#{s['number']}"
            lines.append(f"- {prefix} {s['title']} ({s['reason']})")
    lines += [
        "",
        f"- **Release:** [`{summary['tag']}`](https://github.com/{repo}/releases/tag/{summary['tag']})",
    ]
    lines += install_check_lines(summary)
    if summary["run_url"]:
        lines.append(f"- **Verify run:** [{summary['verify_outcome']}]({summary['run_url']})")
    return "\n".join(lines) + "\n"


def ensure_pinned_release_issue(client: SummaryClient, repo: str, version: str, dry_run: bool = False) -> dict:
    """Find or create 'Release X.Y.Z', reopen if closed, and pin it (unpinning older Release pins)."""
    title = f"Release {version}"
    existing = client.find_issue_by_title(repo, title)
    if existing:
        issue = existing
        if existing.get("state") == "CLOSED":
            return issue
    else:
        if dry_run:
            return {"number": 0, "title": title, "state": "OPEN", "url": ""}
        body = (
            f"Verification status for [`server-v{version}`]"
            f"(https://github.com/{repo}/releases/tag/server-v{version}).\n\n"
            "The latest verification summary is posted below so one place says whether this release is ready to deploy.\n"
        )
        issue = client.create_issue(repo, title, body)

    if dry_run:
        return issue

    owner, name = repo.split("/", 1)
    try:
        pinned_data = client.graphql(PINNED_QUERY, o=owner, r=name)
        pinned_nodes = (
            pinned_data.get("data", {})
            .get("repository", {})
            .get("pinnedIssues", {})
            .get("nodes", [])
        )
        pinned_nums = set()
        for node in pinned_nodes:
            pi = (node or {}).get("issue") or {}
            pnum = pi.get("number")
            ptitle = pi.get("title") or ""
            if not pnum:
                continue
            pinned_nums.add(pnum)
            if pnum != issue["number"] and ptitle.startswith("Release "):
                client.unpin_issue(repo, pnum)
        if issue["number"] not in pinned_nums:
            client.pin_issue(repo, issue["number"])
    except RuntimeError as exc:
        print(f"Warning: could not update pinned issues for #{issue['number']}: {exc}", file=sys.stderr)
    return issue


def publish_summary(
    client: SummaryClient,
    repo: str,
    board: str,
    version: str,
    verify_outcome: str = "success",
    run_url: str = "",
    limit_resets: str = "",
    dry_run: bool = False,
) -> tuple[dict, dict, str]:
    """Compute summary, ensure pinned 'Release X.Y.Z' issue, and post/update its one summary comment."""
    summary = collect_release_status(client, repo, board, version, verify_outcome=verify_outcome, run_url=run_url, limit_resets=limit_resets)
    comment_body = render_summary_comment(summary, repo)
    issue = ensure_pinned_release_issue(client, repo, summary["version"], dry_run=dry_run)
    if not dry_run:
        marker = f"{MARKER_PREFIX} {summary['version']} -->"
        comments = client.list_comments(repo, issue["number"])
        existing_comment = next(
            (
                c
                for c in comments
                if (c.get("body") or "").startswith(marker)
                and _is_trusted_author((c.get("user") or {}).get("login"), c.get("author_association"))
            ),
            None,
        )
        if existing_comment:
            client.update_comment(repo, existing_comment["id"], comment_body)
        else:
            client.post_comment(repo, issue["number"], comment_body)
    return summary, issue, comment_body


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--version", required=True)
    ap.add_argument("--repo", default="rzvdaniel/automaton")
    ap.add_argument("--board", default="rzvdaniel/17")
    ap.add_argument("--verify-outcome", default="success")
    ap.add_argument("--run-url", default="")
    ap.add_argument("--limit-resets", default="", help="UTC time the Claude usage limit resets, while the verification waits for it")
    ap.add_argument("--full-check-result", default="", help="Result of the running full check job (success, failure, cancelled)")
    ap.add_argument("--full-check-url", default="")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--ensure-issue", action="store_true", help="Create/pin the Release X.Y.Z issue without posting a summary comment")
    ap.add_argument("--update-existing", action="store_true", help="Only refresh the install check lines of an already posted summary")
    ap.add_argument("--summary-file", default=os.environ.get("GITHUB_STEP_SUMMARY", ""))
    args = ap.parse_args(argv)

    client = SummaryClient(os.environ.get("AGENT_GH", "gh"))
    if args.update_existing:
        result = args.full_check_result.lower()
        override = None if not result or result == "skipped" else ("passed" if result == "success" else result, args.full_check_url)
        updated = update_install_check(client, args.repo, args.board, args.version, dry_run=args.dry_run, full_override=override)
        sys.stdout.write("Summary updated\n" if updated else "No posted summary to update\n")
        return 0
    if args.ensure_issue:
        clean, _ = normalize_version(args.version)
        issue = ensure_pinned_release_issue(client, args.repo, clean, dry_run=args.dry_run)
        sys.stdout.write(f"Summary issue: {issue.get('url') or issue.get('title')}\n")
        return 0
    _, issue, comment_body = publish_summary(
        client,
        repo=args.repo,
        board=args.board,
        version=args.version,
        verify_outcome=args.verify_outcome,
        run_url=args.run_url,
        limit_resets=args.limit_resets,
        dry_run=args.dry_run,
    )
    header = f"Summary issue: {issue.get('url') or issue.get('title')}\n\n"
    sys.stdout.write(header + comment_body)
    if args.summary_file:
        with open(args.summary_file, "a", encoding="utf-8") as fh:
            fh.write(header + comment_body)
    return 0


if __name__ == "__main__":
    sys.exit(main())
