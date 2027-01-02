using System.CommandLine;
using System.CommandLine.Invocation;
using Automaton.Cli.Models;
using Automaton.Cli.Services;

namespace Automaton.Cli.Commands;

/// <summary>Updates the connected Automaton server and reports the result; for system administrators.</summary>
internal static class ServerCommand
{
    internal static Command Build(ConfigService config)
    {
        var command = new Command("server", "Update the Automaton server you are logged in to");
        command.AddCommand(BuildUpdate(config));
        command.AddCommand(BuildUpdateStatus(config));
        command.AddCommand(BuildStatus(config));
        command.AddCommand(BuildBackup(config));
        command.AddCommand(BuildBackupStatus(config));
        command.AddCommand(RestoreCheckCommand.Build(config));
        command.AddCommand(BuildPasswordLink(config));
        return command;
    }

    private static Command BuildUpdate(ConfigService config)
    {
        var version = new Option<string?>("--version", "Release to install: latest (default), server-vX.Y.Z or X.Y.Z");
        var wait = new Option<bool>("--wait", "Wait for the update to finish, then verify /health and the installed version");
        var timeout = new Option<int>("--timeout", () => 1800, "Seconds to wait with --wait or --runners");
        var downgrade = new Option<bool>("--allow-downgrade", "Allow installing a release older than the installed one");
        var runners = new Option<bool>("--runners", "Wait for the update, then list every Runner and upgrade those on an old image");
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("update", "Update the server to the latest release or a given version") { version, wait, timeout, downgrade, runners, json };
        command.SetHandler(context => RunAsync(context, config, async (client, asJson, ct) =>
        {
            var requested = ServerUpdateRunner.NormalizeVersion(context.ParseResult.GetValueForOption(version))
                ?? throw new InvalidOperationException("Use --version latest, server-vX.Y.Z or X.Y.Z.");
            var seconds = context.ParseResult.GetValueForOption(timeout);
            if (seconds < 1) throw new InvalidOperationException("--timeout must be 1 or more seconds.");
            var runner = new ServerUpdateRunner(client, Task.Delay, text => (asJson ? Console.Error : Console.Out).WriteLine(text));
            var upgradeRunners = context.ParseResult.GetValueForOption(runners);
            var outcome = await runner.RunAsync(requested, context.ParseResult.GetValueForOption(wait) || upgradeRunners, TimeSpan.FromSeconds(seconds), ct,
                context.ParseResult.GetValueForOption(downgrade));
            WriteOutcome(outcome, asJson);
            if (!outcome.Success || !outcome.Waited) return outcome.Success;
            return await ReportRunnersAsync(client, upgradeRunners, asJson, ct);
        }, json));
        return command;
    }

    /// <summary>Names every Runner and its state; for those on an old image prints the command to upgrade them, or with upgrade, upgrades them.</summary>
    internal static async Task<bool> ReportRunnersAsync(AutomatonApiClient client, bool upgrade, bool asJson, CancellationToken ct)
    {
        var all = (await client.ListRunnersAsync(ct)).EnumerateArray()
            .Select(runner => (Id: runner.GetProperty("id").GetString() ?? "", Name: runner.GetProperty("name").GetString() ?? "?",
                Old: runner.TryGetProperty("upgradeAvailable", out var flag) && flag.ValueKind == System.Text.Json.JsonValueKind.True))
            .ToList();
        var results = new List<object>();
        var success = true;
        if (all.Count == 0) (asJson ? Console.Error : Console.Out).WriteLine("No Runners are registered.");
        foreach (var (id, name, isOld) in all)
        {
            if (!isOld)
            {
                (asJson ? Console.Error : Console.Out).WriteLine($"Runner {name}: on the current image.");
                results.Add(new { id, name, upgraded = false, state = "Current" });
                continue;
            }
            var command = $"automaton runners upgrade {id} --wait";
            if (!upgrade)
            {
                (asJson ? Console.Error : Console.Out).WriteLine($"Runner {name} is on an old image. Upgrade it with: {command}");
                results.Add(new { id, name, upgraded = false, command });
                continue;
            }
            var outcome = await UpgradeRunnerAsync(client, id, name, command, asJson, ct);
            success &= outcome.Success;
            (asJson ? Console.Error : Console.Out).WriteLine($"Runner {name}: {outcome.Message}");
            results.Add(new { id, name, upgraded = outcome.Success, state = outcome.State, outcome.Message });
        }
        if (asJson && all.Any(runner => runner.Old)) CliJson.Write(new { runners = results });
        return success;
    }

    private static async Task<RunnerUpgradeOutcome> UpgradeRunnerAsync(
        AutomatonApiClient client, string id, string name, string command, bool asJson, CancellationToken ct)
    {
        var upgrader = new RunnerUpgradeRunner(client, Task.Delay, text => (asJson ? Console.Error : Console.Out).WriteLine($"{name}: {text}"));
        try { return await upgrader.RunAsync(id, true, TimeSpan.FromMinutes(10), ct); }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            return new(false, "Failed", exception.Message + $" Run on its server instead, or retry: {command}");
        }
    }

    private static Command BuildStatus(ConfigService config)
    {
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("status", "Show whether the server is healthy and which release it runs") { json };
        command.SetHandler(context => RunAsync(context, config, async (client, asJson, ct) =>
        {
            var (status, version) = await client.GetHealthReportAsync(ct);
            if (asJson) CliJson.Write(new { success = status == "ok", status, version });
            else Console.WriteLine($"Status: {status}{Environment.NewLine}Version: {version ?? "not available (sign in to see it)"}");
            return status == "ok";
        }, json));
        return command;
    }

    private static Command BuildBackup(ConfigService config)
    {
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("backup", "Ask the server to take a backup now (system administrators)") { json };
        command.SetHandler(context => RunAsync(context, config, async (client, asJson, ct) =>
        {
            await client.StartServerBackupAsync(ct);
            const string message = "Backup requested. Check progress with: automaton server backup-status";
            if (asJson) CliJson.Write(new { success = true, message });
            else Console.WriteLine(message);
            return true;
        }, json));
        return command;
    }

    /// <summary>
    /// Run on the server as root: the setup token file under the config directory (root-only) proves it. Needs no
    /// sign-in, so an agent can end an install with a link for the person to set their own password.
    /// </summary>
    private static Command BuildPasswordLink(ConfigService config)
    {
        var email = new Option<string>("--email", "Email address of the administrator") { IsRequired = true };
        var configDir = new Option<string>("--config-dir", () => "/etc/automaton", "Server configuration directory holding secrets/setup-token");
        var server = new Option<string?>("--server", "API URL of the server (default: the server you are logged in to)");
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("password-link", "Create a one-time link, valid for 30 minutes, where an administrator sets their own password (run on the server as root)")
            { email, configDir, server, json };
        command.SetHandler(async context =>
        {
            var asJson = context.ParseResult.GetValueForOption(json);
            try
            {
                var tokenPath = Path.Combine(context.ParseResult.GetValueForOption(configDir)!, "secrets", "setup-token");
                if (!File.Exists(tokenPath))
                    throw new InvalidOperationException($"Cannot read {tokenPath}. Run this on the server as root (sudo), or pass --config-dir.");
                var setupToken = (await File.ReadAllTextAsync(tokenPath, context.GetCancellationToken())).Trim();
                var url = SetupTokenServer(config, context.ParseResult.GetValueForOption(server),
                    context.ParseResult.GetValueForOption(configDir)!, Directory.GetCurrentDirectory());
                using var client = new AutomatonApiClient(url);
                var (link, expiresAt) = await client.CreatePasswordLinkAsync(context.ParseResult.GetValueForOption(email)!, setupToken, context.GetCancellationToken());
                if (asJson) CliJson.Write(new { success = true, url = link, expiresAt });
                else
                {
                    Console.WriteLine(link);
                    Console.Error.WriteLine($"Valid once, until {expiresAt.ToUniversalTime():u}. Open it to choose a password; run this command again for a new link.");
                }
            }
            catch (Exception exception)
            {
                if (asJson) CliJson.Write(new { success = false, error = exception.Message });
                else Console.Error.WriteLine(exception.Message);
                context.ExitCode = 1;
            }
        });
        return command;
    }

    // Under sudo the login of the person who installed is not found, so the server's own installation.json comes first.
    internal static string SetupTokenServer(ConfigService config, string? named, string configDir, string directory)
    {
        if (!string.IsNullOrWhiteSpace(named)) return named;
        if (InstalledApiUrl(configDir) is { } installed) return installed;
        var url = config.ResolveCredentials(directory: directory).server;
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Pass --server with the API URL, or run automaton login first.");
        config.RequireServerYouChose(url, "the setup token");
        return url;
    }

    /// <summary>The API address of the server installed in this configuration directory (https://api.DOMAIN), if there is one.</summary>
    internal static string? InstalledApiUrl(string configDir)
    {
        try
        {
            var path = Path.Combine(configDir, "installation.json");
            if (!File.Exists(path)) return null;
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var domain = document.RootElement.TryGetProperty("domain", out var value) ? value.GetString() : null;
            return string.IsNullOrWhiteSpace(domain) ? null : $"https://api.{domain}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static Command BuildBackupStatus(ConfigService config)
    {
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("backup-status", "Show the last backup and when the next scheduled backup runs") { json };
        command.SetHandler(context => RunAsync(context, config, async (client, asJson, ct) =>
        {
            var status = await client.GetServerBackupsAsync(ct);
            if (asJson) CliJson.Write(new { success = true, status.Available, status.LastAttemptAt, status.LastSuccessAt, status.LastError, status.NextRunAt, status.RequestPending, status.TriggerAvailable });
            else
            {
                Console.WriteLine($"Backups: {(status.Available ? "set up" : "not set up on this server")}");
                Console.WriteLine($"Last successful backup: {status.LastSuccessAt?.ToString("O") ?? "never"}");
                Console.WriteLine($"Next scheduled backup: {status.NextRunAt?.ToString("O") ?? "unknown"}");
                if (status.RequestPending) Console.WriteLine("A backup has been requested and is waiting for the server.");
                if (status.LastError is not null) Console.WriteLine($"Last error: {status.LastError}");
            }
            return true;
        }, json));
        return command;
    }

    private static Command BuildUpdateStatus(ConfigService config)
    {
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("update-status", "Show the last server update and its log") { json };
        command.SetHandler(context => RunAsync(context, config, async (client, asJson, ct) =>
        {
            var status = await client.GetServerUpdateAsync(ct);
            if (asJson) CliJson.Write(new { success = true, status.CurrentVersion, status.TriggerAvailable, status.Run, status.Log });
            else WriteStatus(status);
            return true;
        }, json));
        return command;
    }

    internal static async Task RunAsync(
        InvocationContext context, ConfigService config, Func<AutomatonApiClient, bool, CancellationToken, Task<bool>> body, Option<bool> json)
    {
        var asJson = context.ParseResult.GetValueForOption(json);
        try
        {
            var (server, apiKey) = config.ResolveCredentials(directory: Directory.GetCurrentDirectory());
            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("Run automaton login to connect to your server.");
            using var client = new AutomatonApiClient(server, apiKey);
            if (!await body(client, asJson, context.GetCancellationToken())) context.ExitCode = 1;
        }
        catch (Exception exception)
        {
            if (asJson) CliJson.Write(new { success = false, error = exception.Message });
            else Console.Error.WriteLine(exception.Message);
            context.ExitCode = 1;
        }
    }

    private static void WriteOutcome(ServerUpdateOutcome outcome, bool asJson)
    {
        if (asJson)
        {
            CliJson.Write(new
            {
                success = outcome.Success,
                message = outcome.Message,
                requestedVersion = outcome.RequestedVersion,
                run = outcome.Run,
                log = outcome.Log
            });
            return;
        }
        if (outcome.Success)
        {
            Console.WriteLine(outcome.Message);
            return;
        }
        Console.Error.WriteLine(outcome.Message);
        if (!string.IsNullOrWhiteSpace(outcome.Log))
        {
            Console.Error.WriteLine("Last log lines:");
            foreach (var line in outcome.Log.TrimEnd().Split('\n').TakeLast(40)) Console.Error.WriteLine("  " + line.TrimEnd('\r'));
        }
    }

    private static void WriteStatus(ServerUpdateStatus status)
    {
        Console.WriteLine($"Current version: {status.CurrentVersion ?? "Unknown"}");
        if (!status.TriggerAvailable)
            Console.WriteLine("Updates from Studio and the CLI are not enabled on this server. Run sudo bash /opt/automaton-server/update.sh once on the server.");
        if (status.Run is not { } run)
        {
            Console.WriteLine("No update has been requested yet.");
            return;
        }
        Console.WriteLine($"Last update: {run.State}");
        Console.WriteLine($"Requested version: {run.RequestedVersion ?? "-"}");
        Console.WriteLine($"From: {run.FromVersion ?? "-"}  To: {run.ToVersion ?? "-"}");
        Console.WriteLine($"Started: {run.StartedAtUtc?.ToString("O") ?? "-"}  Finished: {run.FinishedAtUtc?.ToString("O") ?? "-"}");
        if (run.RecoveryBackup is not null) Console.WriteLine($"Recovery backup: {run.RecoveryBackup}");
        if (run.Message is not null) Console.WriteLine(run.Message);
        if (!string.IsNullOrWhiteSpace(status.Log))
        {
            Console.WriteLine("Log:");
            Console.WriteLine(status.Log.TrimEnd());
        }
    }
}
