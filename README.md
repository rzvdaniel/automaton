<div align="center">

<img src="docs/images/logo.svg" width="64" height="64" alt="Automaton logo">

# Automaton

**A small cloud of your own.**

Deploy apps, APIs and jobs on servers you own, with backups, monitoring and logs built in. No autoscaling or multi-region failover: built for small and medium workloads.

[![License: Apache 2.0](https://img.shields.io/badge/license-Apache%202.0-blue.svg)](LICENSE)
[![Latest release](https://img.shields.io/github/v/release/rzvdaniel/automaton?label=release)](https://github.com/rzvdaniel/automaton/releases)
[![Tests](https://github.com/rzvdaniel/automaton/actions/workflows/tests.yml/badge.svg)](https://github.com/rzvdaniel/automaton/actions/workflows/tests.yml)
[![CLI on NuGet](https://img.shields.io/nuget/v/Automaton.Cli?label=CLI)](https://www.nuget.org/packages/Automaton.Cli)

[Website](https://automaton.monster) · [Docs](https://automaton.monster/docs/) · [Live apps](https://store.automaton.monster) · [Catalog](https://automaton.monster/catalog) · [Roadmap](ROADMAP.md)

<img src="docs/images/studio-catalog.png" width="800" alt="Automaton Studio: the app catalog, with apps you can install in one click">

</div>

Install ready-made apps from open catalogs, or deploy your own. **Automaton runs all of them** on servers you own: sign-in, sharing, an app store, secrets, backups and safe updates. Your data stays where you decide, and the cost is the server you rent. Open source under Apache 2.0.

## Why Automaton

- **Self-hosted first.** Your server, your data, your domain — install from catalogs or deploy with the CLI. Coding agents can drive the same workflows when you use them.
- **Private by default.** Nothing is public until you share it, with your team or with everyone.
- **HTTPS out of the box.** Every app gets its own address, with Let's Encrypt certificates requested and renewed for you.
- **A catalog of ready apps.** Analytics, monitoring, bookmarks and backups, installed in one click, or install any app straight from a GitHub repository.
- **Runs any stack.** An app is any language or framework that runs in a container, described in one `automaton.json`.
- **No lock-in.** Your server, your data, your domain. Open source under Apache 2.0.

## Get started

**By hand.** Point `your-domain.com` and `*.your-domain.com` to the server (DNS only), open ports 80, 443 and 5671, then:

```bash
curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/scripts/install-automaton.sh -o install-automaton.sh
sudo bash install-automaton.sh --domain your-domain.com --email you@your-domain.com
```

**With a coding agent.** Give it a Linux server, a domain and an email, and point it to [Work with AI](https://automaton.monster/docs/work-with-ai). It installs Automaton and hands you a one-time link to choose your password.

**The CLI.** No .NET needed:

```bash
curl -fsSL https://github.com/rzvdaniel/automaton/releases/latest/download/install.sh | sh
```

On Windows, in PowerShell: `irm https://github.com/rzvdaniel/automaton/releases/latest/download/install.ps1 | iex`. With the .NET 10 SDK you can use `dotnet tool install -g Automaton.Cli` instead.

Then [create the administrator and add a Runner](https://automaton.monster/docs/install) and [deploy your first app](https://automaton.monster/docs/work-with-ai).

In our tests, the installer finished in about 2 minutes, and an AI agent went from an empty server to a live app in about 6 ([measurements](https://github.com/rzvdaniel/automaton/issues/561)).

<div align="center">
<img src="docs/images/website-home.png" width="800" alt="The Automaton website: your AI agent, Studio, the app store, team-only apps and public links around your own server">
</div>

## Is it for you?

It fits if you build or install many small apps, tools or automations and want them on servers you control, whether you write them by hand or with an AI agent. It does not fit if you need autoscaling, multi-region failover or a hosted service to sign up for.

> **Early access.** Automaton runs our own production server and is ready to use, but it is still growing. Read [What is Automaton](https://automaton.monster/docs/what-is-automaton) before you rely on it.

## For AI agents

Start with [llms.txt](https://automaton.monster/llms.txt). In an app folder, read the generated `AGENTS.md` and `automaton.json` ([reference](https://automaton.monster/docs/build-an-app)). Working on this repository: read [AGENTS.md](AGENTS.md).

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md), and report security problems as [SECURITY.md](SECURITY.md) describes.

## License

[Apache 2.0](LICENSE)
