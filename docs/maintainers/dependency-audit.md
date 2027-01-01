# Dependency audit

- Pull requests: `tests.yml` runs `scripts/audit-compare.sh`, which fails only on advisories the PR adds versus its base branch: high or critical in shipped packages for Studio, critical for the website until the picomatch advisory is fixed (#1287).
- Pushes to `main` keep the full `npm audit` gate, so a merged advisory still breaks the build until someone fixes it.
- Nightly: `dependency-audit.yml` audits all three Vue projects including dev tools. It opens or updates one issue labelled `dependency-advisory` and closes it when the audit is clean. Run it by hand from the Actions tab.
- Dependabot checks npm, NuGet, Docker images and GitHub Actions every week (`.github/dependabot.yml`): one pull request per area for minor and patch updates, a separate one for each major. NuGet majors come once per project that uses the package, except test packages, which share one.
- .NET and MediatR majors are not proposed: we stay on .NET 10 LTS, and newer MediatR majors have a commercial license. Larger updates that need their own change are paused under `ignore` in the same file and listed in #2971. Remove the pause in the pull request that does the update. Pause with `update-types`, never with `versions`, which also stops security updates. NuGet is different: there a paused major also stops a security update that needs that major, so watch the open alerts on GitHub's Security page.
- A new version waits 7 days before Dependabot proposes it (`cooldown`), because an agent installs and merges updates unattended and hijacked releases are usually found within days. Security updates do not wait.
- Dependabot does not refresh an open update when `main` changes (`rebase-strategy: disabled`), because each refresh ran all tests again. Its test result can be old, and it can have a conflict. This includes security updates. To refresh one, comment `@dependabot rebase`. Updates that were open when this setting was merged (#2967) may still refresh until they are 30 days old.
- Licenses: `tests.yml` runs `scripts/ci/license-check.py` over every npm and NuGet package, also the ones our packages bring in. It fails on a license that is not on its list, and on a missing or unclear one. primeicons 8 and PrimeVue 5 went commercial, so they fail and we stay on 7 and 4.
- When the license check fails, leave that update out. Only the owner adds a license or an exception to the list. Docker images and Python packages are not checked.
- An area with 20 open update pull requests (NuGet: 50) gets no new ones until some are merged or closed. Security updates have their own limit.
- Not covered: the Python packages of the Runner image and the images in the Compose files. Update those by hand.

## Weekly updates

`package-updates.yml` starts an agent for them by itself, one area a day: Tuesday npm, Wednesday NuGet, Thursday Docker,
Friday GitHub Actions. Updates that fix an open security alert start the next morning, in any area. At most one agent starts a day, security first:
a second area with security updates follows the next day, and normal updates then wait for their next weekly day. It files one issue with the Dependabot pull requests that have no comment from `rzvdaniel` or
`rzvdaniel-bot` yet. So **a comment is the answer**: write the reason on every update you leave out, or it is tried again
the next week (a security update: the next day). A comment that starts with "Not yet" (the version is too new) is no answer on the area's weekly day. While an area's issue is open, nothing new starts for that area. To stop it, disable the workflow on the
Actions page. The daily report still lists everything older than a day under **Package updates waiting**.

Whoever handles them, an agent or a person, starts with the packages in the open Dependabot alerts:

1. **Minor and patch:** read the release notes of packages that ship, and wait for green CI.
2. Dependabot's description does not pass the merge gate. Edit it: name an issue (`Part of #N`) and add **How verified**,
   **Risk**, **How to revert** and **Docs** ([write-pr skill](../../.agents/skills/automaton-write-pr/SKILL.md)). To take several
   pull requests together, or when code must change too, open your own instead.
3. Get the independent review and merge through the gate like any other change.
4. **Major:** create an issue with what breaks and how it is tested, or close the pull request with the reason.
5. **An alert with no fix:** check whether our code reaches the problem. Dismiss it on GitHub only with that reason written down.
