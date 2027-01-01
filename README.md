<div align="center">

<img src="docs/images/logo.svg" width="64" height="64" alt="Automaton logo">

# Automaton

**A small cloud of your own.**

Deploy apps, APIs and jobs on servers you own, with backups, monitoring and logs built in. No autoscaling or multi-region failover: built for small and medium workloads.

[![License: Apache 2.0](https://img.shields.io/badge/license-Apache%202.0-blue.svg)](LICENSE)
[![Latest release](https://img.shields.io/github/v/release/rzvdaniel/automaton?label=release)](https://github.com/rzvdaniel/automaton/releases)
[![Tests](https://github.com/rzvdaniel/automaton/actions/workflows/tests.yml/badge.svg)](https://github.com/rzvdaniel/automaton/actions/workflows/tests.yml)
[![CLI on NuGet](https://img.shields.io/nuget/v/Automaton.Cli?label=CLI)](https://www.nuget.org/packages/Automaton.Cli)

[Website](https://automaton.monster) · [Docs](https://automaton.monster/docs/) · [Live apps](https://store.automaton.monster) · [Blog](https://blog.automaton.monster) · [Roadmap](ROADMAP.md)

<img src="docs/images/studio-home.png" width="800" alt="Automaton Studio: the home page with pinned apps that show disk use, backups, logs, blocked addresses and website checks">

</div>

## What is a small cloud?

A big cloud gives you addresses, sign-in, logs, backups and updates for your apps, and a bill to match. Automaton gives you the same everyday things on a server you own or rent. You pay for the server, and your data stays where you decide.

Every app, yours or one you found on GitHub, is a folder with one small file, `automaton.json`. It says how to start the app, where its data goes and how to check that it is healthy:

```json
{
  "name": "Hello",
  "application": {
    "runtime": {
      "image": "node:22-slim",
      "command": { "executable": "node", "arguments": ["server.mjs"] },
      "port": 8080
    },
    "health": { "path": "/health" },
    "storage": { "dataDirectory": "data" }
  }
}
```

`automaton new "Hello" --template node` creates the app and writes this file for you. Then run `automaton deploy`, and the app gets its own HTTPS address, sign-in, logs and backups. It stays private until you share it. See [Build an app](https://automaton.monster/docs/build-an-app).

## Why Automaton

- **Your apps or ready ones.** Deploy your own with the CLI, or install from a catalog. A coding agent can do both for you.
- **Your AI can run it.** An AI agent can install the server, deploy apps, read logs, fix problems and update everything, so little maintenance is left for you. You keep the decisions: passwords, the backup key, permissions and deletions.
- **Private by default.** Nothing is public until you share it, with your team or with everyone.
- **HTTPS out of the box.** Every app gets its own address, with Let's Encrypt certificates requested and renewed for you.
- **A catalog of ready apps.** Install monitoring, backups and more in one click from the [catalog](https://automaton.monster/catalog), or any app straight from a GitHub repository.
- **Runs any stack.** An app is any language or framework that runs in a container, described in one `automaton.json`.
- **No lock-in.** Your server, your data, your domain. Open source under Apache 2.0.

## Get started

**With your AI (recommended).** Rent a Linux server, point your domain at it and ask your AI to [install Automaton](https://automaton.monster/docs/install). It does the setup and gives you a one-time link where you choose your password. Then it can [build and deploy your first app](https://automaton.monster/docs/work-with-ai).

**By hand.** Point `your-domain.com` and `*.your-domain.com` to the server (DNS only), open ports 80, 443 and 5671, then:

```bash
curl -fL https://raw.githubusercontent.com/rzvdaniel/automaton/main/scripts/install-automaton.sh -o install-automaton.sh
sudo bash install-automaton.sh --domain your-domain.com --email you@your-domain.com
```

**The CLI.** No .NET needed:

```bash
curl -fsSL https://github.com/rzvdaniel/automaton/releases/latest/download/install.sh | sh
```

On Windows, in PowerShell: `irm https://github.com/rzvdaniel/automaton/releases/latest/download/install.ps1 | iex`. With the .NET 10 SDK you can use `dotnet tool install -g Automaton.Cli` instead.

In our tests, the installer finished in about 2 minutes, and an AI agent went from an empty server to a live app in about 6 ([measurements](https://github.com/rzvdaniel/automaton/issues/561)).

<div align="center">
<img src="docs/images/website-home.png" width="800" alt="The Automaton website: your apps, Studio, catalogs, the app store, team-only apps and public links around your own server">
</div>

## Is it for you?

It fits if you build or install many small apps, tools or automations and want them on servers you control, whether you write them by hand or with an AI agent. It does not fit if you need autoscaling, multi-region failover or a hosted service to sign up for.

> **Early access.** Automaton runs our own production server and is ready to use, but it is still growing. Read [What is Automaton](https://automaton.monster/docs/what-is-automaton) before you rely on it.

## From the blog

- [Your own servers, without the DevOps](https://blog.automaton.monster/your-own-servers-without-the-devops/): from an empty server to running apps.
- [A small cloud of your own](https://blog.automaton.monster/a-small-cloud-of-your-own-any-app-yours-or-theirs-in-one-file/): any app, yours or theirs, in one file.
- [How I build Automaton with AI agents](https://blog.automaton.monster/how-i-build-automaton-with-ai-agents-from-ticket-to-production/): from ticket to production.

## For AI agents

Start with [llms.txt](https://automaton.monster/llms.txt). In an app folder, read the generated `AGENTS.md` and `automaton.json` ([reference](https://automaton.monster/docs/build-an-app)). Working on this repository: read [AGENTS.md](AGENTS.md).

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md), and report security problems as [SECURITY.md](SECURITY.md) describes.

## License

[Apache 2.0](LICENSE)
