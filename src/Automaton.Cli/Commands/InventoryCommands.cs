using System.CommandLine;
using System.CommandLine.Invocation;
using Automaton.Cli.Models;
using Automaton.Cli.Services;

namespace Automaton.Cli.Commands;

internal static class InventoryCommands
{
    internal static Command BuildApps(ConfigService config)
    {
        var command = Build(config, "apps", "List apps in your personal workspace", WriteAppsAsync);
        command.AddCommand(BuildShow(config));
        command.AddCommand(BuildDelete(config));
        command.AddCommand(PauseCommand.BuildForApps(config, paused: true));
        command.AddCommand(PauseCommand.BuildForApps(config, paused: false));
        return command;
    }

    private static Command BuildDelete(ConfigService config)
    {
        var app = new Argument<string>("app", "App ID, exact slug or exact name");
        var yes = new Option<bool>("--yes", "Confirm permanent deletion of the app, its runtime and its data");
        var abandon = new Option<bool>("--abandon-offline-runtime",
            "Administrator: the app's Runner is offline for good; delete the app without cleaning up that machine (containers may remain)");
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("delete", "Permanently delete an app, its runtime and its data") { app, yes, abandon, json };
        command.SetHandler(async (InvocationContext context) =>
        {
            var asJson = context.ParseResult.GetValueForOption(json);
            try
            {
                var identifier = context.ParseResult.GetValueForArgument(app);
                if (!context.ParseResult.GetValueForOption(yes))
                    throw new InvalidOperationException($"Pass --yes to permanently delete '{identifier}' with its runtime and data. This cannot be undone.");
                var (server, apiKey) = config.ResolveCredentials(directory: Directory.GetCurrentDirectory());
                if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(apiKey))
                    throw new InvalidOperationException("Run automaton login to connect to your server.");
                using var client = new AutomatonApiClient(server, apiKey);
                var inventory = await client.ListAppInventoryAsync(context.GetCancellationToken());
                var id = ResolveAppId(inventory, identifier);
                var name = inventory.FirstOrDefault(item => item.Id.ToString() == id.ToLowerInvariant())?.Name;
                IReadOnlyList<string> skipped = [];
                if (context.ParseResult.GetValueForOption(abandon))
                    skipped = await client.DeleteAppAbandoningOfflineRuntimesAsync(id, context.GetCancellationToken());
                else await client.DeleteAppAsync(id, context.GetCancellationToken());
                if (asJson) CliJson.Write(new { success = true, appId = id, name, deleted = true, skippedHostCleanup = skipped });
                else
                {
                    Console.WriteLine($"Deleted app {name ?? id} ({id}) with its runtime and data.");
                    foreach (var line in skipped) Console.WriteLine($"Skipped cleanup: {line}");
                }
            }
            catch (Exception exception)
            {
                var message = exception.Message;
                if (System.Text.RegularExpressions.Regex.IsMatch(message, "must be online|did not answer", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    && !context.ParseResult.GetValueForOption(abandon))
                    message += " If the Runner is offline for good, delete anyway with --abandon-offline-runtime (an administrator; the container and its data may stay on that machine).";
                if (asJson) CliJson.Write(new { success = false, error = message });
                else Console.Error.WriteLine(message);
                context.ExitCode = 1;
            }
        });
        return command;
    }

    internal static string ResolveAppId(IReadOnlyCollection<AppInventoryItem> apps, string identifier)
    {
        var value = identifier.Trim();
        if (Guid.TryParse(value, out var guid)) return guid.ToString();
        var matches = apps.Where(item => string.Equals(item.PublicUrl, value, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
            matches = apps.Where(item => string.Equals(item.Name, value, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
            throw new InvalidOperationException($"App '{value}' was not found. Use an app ID, exact slug or exact name.");
        if (matches.Length > 1)
            throw new InvalidOperationException($"More than one app is named '{value}'. Use the app ID: {string.Join(", ", matches.Select(item => item.Id.ToString()))}.");
        return matches[0].Id.ToString();
    }

    private static Command BuildShow(ConfigService config)
    {
        var app = new Argument<string>("app", "App ID or exact slug");
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command("show", "Show an app with its kind, description, pages and OpenAPI path") { app, json };
        command.SetHandler(async (InvocationContext context) =>
        {
            var asJson = context.ParseResult.GetValueForOption(json);
            try
            {
                var (server, apiKey) = config.ResolveCredentials(directory: Directory.GetCurrentDirectory());
                if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(apiKey))
                    throw new InvalidOperationException("Run automaton login to connect to your server.");
                using var client = new AutomatonApiClient(server, apiKey);
                var details = await client.GetAppByIdOrSlugAsync(context.ParseResult.GetValueForArgument(app), context.GetCancellationToken());
                var declaration = CliAppDeclaration.From(details);
                var id = details.GetProperty("id").GetString();
                var name = details.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (asJson)
                {
                    CliJson.Write(new { success = true, id, name, kind = declaration.Kind, description = declaration.Description, pages = declaration.Pages, openApi = declaration.OpenApi });
                    return;
                }
                Console.WriteLine($"{name} ({id})");
                Console.WriteLine($"Kind: {declaration.Kind}");
                Console.WriteLine($"Description: {declaration.Description ?? "-"}");
                Console.WriteLine($"OpenAPI: {declaration.OpenApi ?? "-"}");
                Console.WriteLine("Pages: " + (declaration.Pages.Count == 0 ? "-" : string.Join(", ", declaration.Pages.Select(page => $"{page.Label} ({page.Path})"))));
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

    internal static Command BuildInstallationStatus(ConfigService config)
        => Build(config, "installation-status", "Show server version, resource counts and last backup", WriteInstallationAsync);

    private static Command Build(
        ConfigService config, string name, string description, Func<AutomatonApiClient, string, bool, CancellationToken, Task> write)
    {
        var json = new Option<bool>("--json", "Print the result as JSON");
        var command = new Command(name, description) { json };
        command.SetHandler(async (InvocationContext context) =>
        {
            var asJson = context.ParseResult.GetValueForOption(json);
            try
            {
                var (server, apiKey) = config.ResolveCredentials(directory: Directory.GetCurrentDirectory());
                if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(apiKey))
                    throw new InvalidOperationException("Run automaton login to connect to your server.");
                using var client = new AutomatonApiClient(server, apiKey);
                await write(client, server, asJson, context.GetCancellationToken());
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

    private static async Task WriteAppsAsync(AutomatonApiClient client, string server, bool asJson, CancellationToken cancellationToken)
    {
        var inventory = await client.ListAppInventoryAsync(cancellationToken);
        var apps = inventory.Select(app => new
        {
            app.Id,
            app.Name,
            runner = app.Runner?.Name,
            status = app.IsPaused ? "Paused" : app.LiveEnvironment?.Status ?? "Unassigned",
            pausedReason = PausedReasonOf(app),
            publicUrl = app.CanLaunchPublicly && !string.IsNullOrWhiteSpace(app.PublicUrl)
                ? CliAppUrlBuilder.BuildPublishedUrl(server, app.PublicUrl)
                : null,
            error = app.LiveEnvironment?.LastDeploymentError,
            hasRunningVersion = app.LiveEnvironment?.LastSuccessfulDeploymentAtUtc is not null,
            notice = NoticeOf(app)
        }).ToArray();
        if (asJson)
        {
            CliJson.Write(new { success = true, apps });
            return;
        }
        Console.WriteLine("ID\tName\tRunner\tStatus\tPublic URL");
        foreach (var app in apps)
            Console.WriteLine($"{app.Id}\t{app.Name}\t{app.runner ?? "-"}\t{app.status}\t{app.publicUrl ?? "-"}");
        WritePausedReasons(apps.Select(app => (app.Name, app.pausedReason)));
        foreach (var app in apps.Where(app => app.error is { Length: > 0 }))
            Console.WriteLine(DescribeFailedDeploy(app.Name, app.error!, app.hasRunningVersion));
        WriteNotices(apps.Select(app => (app.Name, app.notice)));
    }

    private static string? PausedReasonOf(AppInventoryItem app) => app.IsPaused ? app.PausedReason : null;

    private static string? NoticeOf(AppInventoryItem app) => app.LiveEnvironment?.RuntimeNotice;

    internal static void WriteNotices(IEnumerable<(string Name, string? Notice)> apps)
    {
        foreach (var (name, notice) in apps.Where(app => app.Notice is { Length: > 0 }))
            Console.WriteLine($"\n{name}: {StripControlCharacters(notice!)}");
    }

    private static void WritePausedReasons(IEnumerable<(string Name, string? Reason)> apps)
    {
        foreach (var (name, reason) in apps.Where(app => app.Reason is { Length: > 0 }))
            Console.WriteLine($"\n{name}: paused. Reason: {StripControlCharacters(reason!)}");
    }

    /// <summary>Drops terminal control characters (such as escape sequences) from text another person wrote; newlines stay.</summary>
    internal static string StripControlCharacters(string text) =>
        string.Concat(text.Where(c => c == '\n' || !char.IsControl(c)));

    internal static string DescribeFailedDeploy(string name, string error, bool hasRunningVersion) =>
        $"\n{name}: the last deploy failed: {error.TrimEnd('.')}.{(hasRunningVersion ? " The app still runs the previous version." : "")}";

    private static async Task WriteInstallationAsync(AutomatonApiClient client, string server, bool asJson, CancellationToken cancellationToken)
    {
        var status = await client.GetInstallationSummaryAsync(cancellationToken);
        if (asJson)
        {
            CliJson.Write(status);
            return;
        }
        Console.WriteLine($"Version: {status.Version ?? "Unknown"}");
        Console.WriteLine($"Users: {status.Users}");
        Console.WriteLine($"Apps: {status.Apps}");
        Console.WriteLine($"Runners: {status.Runners}");
        Console.WriteLine($"Last backup: {status.LastBackupAt?.ToString("O") ?? "Unknown"}");
    }
}
