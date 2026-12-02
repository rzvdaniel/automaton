# Dependency audit

- Pull requests: `tests.yml` runs `scripts/audit-compare.sh`, which fails only on advisories the PR adds versus its base branch: high or critical in shipped packages for Studio, critical for the website until the picomatch advisory is fixed (#1287).
- Pushes to `main` keep the full `npm audit` gate, so a merged advisory still breaks the build until someone fixes it.
- Nightly: `dependency-audit.yml` audits all three Vue projects including dev tools. It opens or updates one issue labelled `dependency-advisory` and closes it when the audit is clean. Run it by hand from the Actions tab.
- Dependabot opens weekly npm updates for the three projects, with dev dependencies grouped.
