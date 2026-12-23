using System.CommandLine;
using System.Text.Json;
using Automaton.Cli.Services;
using Spectre.Console;

namespace Automaton.Cli.Commands;

/// <summary>automaton catalog list and install: find an app in the server's catalog and install it, set its settings and secrets and deploy it, without Studio.</summary>
public static class CatalogInstallCommand
{
    public static Command BuildList(ConfigService config)
    {
        var search = new Option<string?>("--search", "Only apps whose name, summary or tags match");
        var category = new Option<string?>("--category", "Only this category");
        var source = new Option<string?>("--source", "Only this catalog source id (see automaton catalog sources list)");
        var installed = new Option<bool>("--installed", "Only apps you already installed");
        var refresh = new Option<bool>("--refresh", "Read the catalog sources again now instead of the server's copy (up to 10 minutes old); at most once a minute");
        var json = new Option<bool>("--json", "Print the result as JSON (for agents)");
        var command = new Command("list", "List the apps in the catalog with their source, id and requested permissions.\nExample: automaton catalog list --search flow") { search, category, source, installed, refresh, json };
        command.SetHandler(async context =>
        {
            var parsed = context.ParseResult;
            var asJson = parsed.GetValueForOption(json);
            await RunAsync(asJson, async () =>
            {
                using var client = Connect(config);
                var apps = await AllAsync(client, parsed.GetValueForOption(search), parsed.GetValueForOption(category), parsed.GetValueForOption(source), parsed.GetValueForOption(installed), parsed.GetValueForOption(refresh));
                if (asJson) { CliJson.Write(new { success = true, apps }); return; }
                RenderList(apps, AnsiConsole.Console);
            });
        });
        return command;
    }

    internal static void RenderList(IReadOnlyList<JsonElement> apps, IAnsiConsole console)
    {
        var table = new Table().AddColumn(new TableColumn("Id").NoWrap()).AddColumn(new TableColumn("Source").NoWrap()).AddColumns("Name", "Category", "Permissions", "Installed");
        foreach (var app in apps)
            table.AddRow(Markup.Escape(Text(app, "id")), Markup.Escape(Text(app, "sourceId")), Markup.Escape(Text(app, "name")), Markup.Escape(Text(app, "category")),
                Markup.Escape(string.Join(", ", Strings(app, "permissions"))), Text(app, "installedAppId").Length > 0 ? "yes" : "");
        console.Write(table);
        console.WriteLine(apps.Count == 0 ? "No apps found." : $"{apps.Count} app(s). Install one with: automaton catalog install <id>");
    }

    public static Command BuildInstall(ConfigService config)
    {
        var id = new Argument<string>("id", "The app id from automaton catalog list");
        var source = new Option<string?>("--source", "Catalog source id, when two sources have an app with this id");
        var name = new Option<string?>("--name", "Name of your install (default: the app's name)");
        var runner = new Option<string?>("--runner", "Runner id or name to run it on (default: the first online Runner you can use; the install is refused when there is none)");
        var setting = new Option<string[]>("--setting", "NAME=VALUE for a setting the app declares; repeat for more (settings are not secret)") { AllowMultipleArgumentsPerToken = false };
        var secretsFile = new Option<string?>("--secrets-file", "File with NAME=VALUE lines for the app's secrets (never pass a secret as an argument)");
        var secretsStdin = new Option<bool>("--secrets-stdin", "Read the secrets as NAME=VALUE lines from standard input");
        var secretFile = new Option<string[]>("--secret-file", "NAME=PATH: read one secret's value from a file, line breaks kept (for a multi-line secret such as an SSH key); repeat for more");
        var wait = new Option<bool>("--wait", "Wait until the deployment has finished and report whether it succeeded");
        var json = new Option<bool>("--json", "Print the result as JSON (for agents)");
        var (noSchedules, schedule) = ScheduleOptions();
        var command = new Command("install",
            "Install a catalog app, save its settings and secrets and deploy it. It prints the pinned commit and the permissions the app requests first.\n" +
            "Example: automaton catalog install flow-check --name my-flow --runner main --setting INTERVAL=60 --secrets-file ~/flow-secrets --wait\n" +
            "Secrets come only from --secrets-file, --secrets-stdin or, in a terminal, a hidden prompt.")
        { id, source, name, runner, setting, secretsFile, secretsStdin, secretFile, wait, noSchedules, schedule, json };
        command.SetHandler(async context =>
        {
            var parsed = context.ParseResult;
            var asJson = parsed.GetValueForOption(json);
            await RunAsync(asJson, () => InstallAsync(config, parsed.GetValueForArgument(id), parsed.GetValueForOption(source), parsed.GetValueForOption(name),
                parsed.GetValueForOption(runner), parsed.GetValueForOption(setting) ?? [], parsed.GetValueForOption(secretsFile),
                parsed.GetValueForOption(secretsStdin), parsed.GetValueForOption(secretFile) ?? [], parsed.GetValueForOption(wait), asJson, parsed.GetValueForOption(noSchedules), parsed.GetValueForOption(schedule) ?? []));
        });
        return command;
    }

    public static Command BuildInstallGit(ConfigService config)
    {
        var repo = new Argument<string>("repo", "GitHub repository as owner/name");
        var folder = new Option<string?>("--folder", "Folder inside the repository (default: the repository root)");
        var branch = new Option<string?>("--branch", "Branch or tag (default: the repository's default branch)");
        var name = new Option<string?>("--name", "Name of the new app");
        var runner = new Option<string?>("--runner", "Runner id or name (default: the first online Runner you can use)");
        var tokenSecret = new Option<string?>("--token-secret", "Name of the secret in your personal vault that holds a read-only token for a private repository (default: GIT_ACCESS_TOKEN when it exists)");
        var wait = new Option<bool>("--wait", "Wait until the deployment has finished and report whether it succeeded");
        var json = new Option<bool>("--json", "Print the result as JSON (for agents)");
        var command = new Command("install-git",
            "Install an app straight from a GitHub repository at the newest commit of a branch, and deploy it.\n" +
            "For a private repository, first save a read-only token in your vault: printf '%s' \"$TOKEN\" | automaton secrets set GIT_ACCESS_TOKEN --user\n" +
            "Example: automaton catalog install-git acme/game --branch main --wait")
        { repo, folder, branch, name, runner, tokenSecret, wait, json };
        command.SetHandler(async context =>
        {
            var parsed = context.ParseResult;
            var asJson = parsed.GetValueForOption(json);
            await RunAsync(asJson, async () =>
            {
                using var client = Connect(config);
                var runnerReference = parsed.GetValueForOption(runner);
                var runnerId = runnerReference is null ? null : RunnerReferenceResolver.Pick(await client.ListRunnersAsync(null), runnerReference, "id", "name");
                var secret = parsed.GetValueForOption(tokenSecret);
                if (secret is null) secret = await HasPersonalSecretAsync(client, "GIT_ACCESS_TOKEN") ? "GIT_ACCESS_TOKEN" : null;
                var app = await client.InstallFromGitAsync(parsed.GetValueForArgument(repo), parsed.GetValueForOption(folder) ?? "", parsed.GetValueForOption(branch) ?? "HEAD", parsed.GetValueForOption(name), runnerId, secret);
                var appId = Text(app, "id");
                if (NoRunner(app) is { } noRunner) throw new InvalidOperationException($"{noRunner}\nThe app was created (app id {appId}) but was not deployed; assign a Runner in Studio, then deploy it.");
                var waitFor = parsed.GetValueForOption(wait);
                var deployment = await client.DeployStoredSourceAsync(appId, waitFor);
                var failure = waitFor ? DeploymentFailure(deployment) : null;
                if (failure is not null) throw new InvalidOperationException($"{failure}\nThe app was created (app id {appId}); fix the problem in Studio, then deploy again.");
                if (asJson) CliJson.Write(new { success = true, appId, name = Text(app, "name"), deployed = waitFor });
                else Console.WriteLine(waitFor ? $"Installed and deployed {Text(app, "name")} (app id {appId})." : $"Installed {Text(app, "name")} (app id {appId}); deployment started. Check it with: automaton apps");
            });
        });
        return command;
    }

    public static Command BuildConnectGit(ConfigService config)
    {
        var app = new Argument<string>("app", "App id or slug of an app you uploaded");
        var repo = new Argument<string>("repo", "GitHub repository as owner/name");
        var folder = new Option<string?>("--folder", "Folder inside the repository (default: the repository root)");
        var branch = new Option<string?>("--branch", "Branch the app follows (default: the repository's default branch)");
        var tokenSecret = new Option<string?>("--token-secret", "Name of the secret in your personal vault that holds a read-only token for a private repository (default: GIT_ACCESS_TOKEN when it exists)");
        var confirm = new Option<bool>("--confirm-replace", "Allow the repository's files to replace the app's current files; without it, only check and report");
        var wait = new Option<bool>("--wait", "Wait until the deployment has finished and report whether it succeeded");
        var json = new Option<bool>("--json", "Print the result as JSON (for agents)");
        var command = new Command("connect-git",
            "Make an app you uploaded get its files and updates from a GitHub repository, and deploy it. It stays the same app: address, data, settings and secrets stay, and the current files are saved as a version.\n" +
            "Example: automaton catalog connect-git my-game acme/game --confirm-replace --wait\n" +
            "Later updates: automaton catalog update my-game")
        { app, repo, folder, branch, tokenSecret, confirm, wait, json };
        command.SetHandler(async context =>
        {
            var parsed = context.ParseResult;
            var asJson = parsed.GetValueForOption(json);
            await RunAsync(asJson, async () =>
            {
                using var client = Connect(config);
                var found = await client.GetAppByIdOrSlugAsync(parsed.GetValueForArgument(app));
                var (appId, name, repository) = (Text(found, "id"), Text(found, "name"), parsed.GetValueForArgument(repo));
                var secret = parsed.GetValueForOption(tokenSecret);
                if (secret is null) secret = await HasPersonalSecretAsync(client, "GIT_ACCESS_TOKEN") ? "GIT_ACCESS_TOKEN" : null;
                var waitFor = parsed.GetValueForOption(wait);
                var deployment = await client.ConnectGitAsync(appId, repository, parsed.GetValueForOption(folder), parsed.GetValueForOption(branch), secret, parsed.GetValueForOption(confirm), waitFor);
                var failure = waitFor ? DeploymentFailure(deployment) : null;
                if (failure is not null) throw new InvalidOperationException($"{failure}\n{name} is connected to {repository}, but this deploy failed. Fix the problem in the repository, then run: automaton catalog update {appId}");
                if (asJson) CliJson.Write(new { success = true, appId, name, repo = repository, deployed = waitFor });
                else Console.WriteLine(waitFor ? $"Connected {name} to {repository} and deployed it." : $"Connected {name} to {repository}; deployment started. Check it with: automaton apps show {appId}");
            });
        });
        return command;
    }

    private static async Task<bool> HasPersonalSecretAsync(AutomatonApiClient client, string name)
        => (await client.ListPersonalSecretsAsync()).EnumerateArray().Any(item => Text(item, "name") == name);

    private static async Task InstallAsync(ConfigService config, string id, string? sourceId, string? name, string? runnerReference,
        string[] settingArguments, string? secretsFile, bool secretsStdin, string[] secretFiles, bool wait, bool asJson, bool noSchedules, string[] scheduleNames)
    {
        // An empty setting counts as not given (Studio skips them too). An explicit empty secret (NAME=) is kept unset, not asked for.
        var settings = CatalogInstallValues.WithoutEmpty(CatalogInstallValues.ParseSettings(settingArguments));
        var givenSecrets = CatalogInstallValues.ReadSecrets(secretsFile, secretsStdin, null, secretFiles);
        var secrets = CatalogInstallValues.WithoutEmpty(givenSecrets);
        using var client = Connect(config);
        var entry = Pick(await AllAsync(client, null, null, sourceId, false, refresh: true), id, sourceId);
        if (entry.TryGetProperty("requiresNewerServer", out var newer) && newer.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException($"{Text(entry, "name")} needs a newer server (version {Text(entry, "minServerVersion")} or later). Nothing was installed.");
        var repo = Text(entry, "repo"); var folder = Text(entry, "folder"); var commit = Text(entry, "commit");
        var installSource = await client.GetCatalogInstallSourceAsync(repo, folder, commit, appId: null);
        var application = installSource.TryGetProperty("application", out var contract) ? contract : default;

        var (unknown, missingSettings, missingSecrets) = CatalogInstallValues.Check(application, settings, givenSecrets); // an explicit NAME= is a decision to leave the secret unset
        if (unknown.Count > 0) throw new InvalidOperationException($"{Text(entry, "name")} does not declare: {string.Join(", ", unknown)}. Nothing was installed.");
        if (missingSettings.Count > 0)
            throw new InvalidOperationException($"Missing required setting(s): {string.Join(", ", missingSettings)}. Add --setting NAME=VALUE for each. Nothing was installed.");
        if (missingSecrets.Count > 0) AskForSecrets(missingSecrets, secrets, secretsStdin, asJson, id);

        var schedules = CatalogSchedules.Select(application, noSchedules, scheduleNames);
        var permissions = Strings(application, "permissions");
        if (!asJson)
        {
            Console.WriteLine($"Installing {Text(entry, "name")} from {repo}{(folder.Length > 0 ? "/" + folder : "")} at commit {commit}.");
            Console.WriteLine(permissions.Count > 0
                ? $"It requests these permissions (an administrator approves them in Studio): {string.Join(", ", permissions)}."
                : "It requests no extra permissions.");
        }
        await CreateAndDeployAsync(client, entry, application, name, runnerReference, settings, secrets, wait, asJson, permissions, schedules);
    }

    private static async Task CreateAndDeployAsync(AutomatonApiClient client, JsonElement entry, JsonElement application, string? name, string? runnerReference,
        Dictionary<string, string> settings, Dictionary<string, string> secrets, bool wait, bool asJson, List<string> permissions, List<JsonElement> schedules)
    {
        var repo = Text(entry, "repo"); var folder = Text(entry, "folder"); var commit = Text(entry, "commit");
        string? runnerId = runnerReference is null ? null : RunnerReferenceResolver.Pick(await client.ListRunnersAsync(null), runnerReference, "id", "name");
        var app = await client.InstallCatalogAppAsync(repo, folder, commit, name, runnerId);
        var appId = Text(app, "id");
        if (NoRunner(app) is { } noRunner) throw new InvalidOperationException($"{noRunner}\nThe app was created (app id {appId}) but was not deployed; assign a Runner in Studio, then deploy it.");
        try
        {
            foreach (var (key, value) in settings.Where(item => application.ValueKind != JsonValueKind.Object || !IsDefault(application, item.Key, item.Value)))
                await client.SetSettingValueAsync(appId, key, value);
            foreach (var (key, value) in secrets.Where(item => application.ValueKind != JsonValueKind.Object || !IsDefault(application, item.Key, item.Value)))
                await client.SetSecretAsync(appId, "app", key, value, null);
            // The schedules name Actions that exist once the app is deployed, so creating them waits for the deployment, as Studio does.
            var waitFor = wait || schedules.Count > 0;
            var deployment = await client.DeployStoredSourceAsync(appId, waitFor);
            var failure = waitFor ? DeploymentFailure(deployment) : null;
            if (failure is not null) throw new InvalidOperationException(failure);
            var (created, existing) = await CatalogSchedules.CreateAsync(client, appId, Text(app, "name"), schedules);
            var operationId = Text(deployment, "operationId");
            if (asJson) CliJson.Write(new { success = true, appId, name = Text(app, "name"), commit, permissions, deployed = waitFor, schedulesCreated = created, operationId = operationId.Length > 0 ? operationId : null });
            else
            {
                Console.WriteLine(waitFor ? $"Installed and deployed {Text(app, "name")} (app id {appId})." : $"Installed {Text(app, "name")} (app id {appId}); deployment started. Check it with: automaton apps");
                PrintSchedules(created, existing);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Includes a timeout while waiting and an unreadable answer: the person must still learn the app id.
            throw new InvalidOperationException($"{exception.Message}\nThe app was created (app id {appId}); fix the problem in Studio or with automaton pull {appId}, then deploy again. Schedules the app declares may be missing: check its Actions tab, or run automaton catalog update to create them.", exception);
        }
    }

    internal static (Option<bool> None, Option<string[]> Names) ScheduleOptions() =>
        (new Option<bool>("--no-schedules", "Do not create the default schedules the app's install manifest offers"),
         new Option<string[]>("--schedule", "Create only the manifest schedule with this name; repeat for more (default: all of them)") { AllowMultipleArgumentsPerToken = false });

    internal static void PrintSchedules(List<string> created, List<string> existing)
    {
        if (created.Count > 0) Console.WriteLine($"Created {created.Count} schedule(s): {string.Join(", ", created)}.");
        if (existing.Count > 0) Console.WriteLine($"Already there: {string.Join(", ", existing)}.");
    }

    /// <summary>A setting left at its default is not saved, so the app keeps following the default.</summary>
    private static bool IsDefault(JsonElement application, string key, string value)
        => CatalogInstallValues.Declared(application, "settings").TryGetValue(key, out var declared)
           && declared.TryGetProperty("default", out var fallback) && fallback.ValueKind == JsonValueKind.String && fallback.GetString() == value;

    internal static void AskForSecrets(List<string> missing, Dictionary<string, string> secrets, bool stdinUsed, bool asJson, string id)
    {
        if (asJson || stdinUsed || Console.IsInputRedirected)
            throw new InvalidOperationException(
                $"Missing secret(s): {string.Join(", ", missing)}.\nPut NAME=VALUE lines in a file only you can read and add --secrets-file <file>, or pipe them with --secrets-stdin, " +
                $"or run automaton catalog install {id} in a terminal to be asked for each one (nothing is echoed). Nothing was installed.");
        foreach (var name in missing)
        {
            var value = CatalogInstallValues.PromptHidden(name);
            secrets[name] = value.Length > 0 ? value : throw new InvalidOperationException($"The value for {name} is empty. Nothing was installed.");
        }
    }

    /// <summary>A message when the server answered with an app that has no Runner (it would never run), otherwise null.</summary>
    internal static string? NoRunner(JsonElement app)
        => app.ValueKind == JsonValueKind.Object && app.TryGetProperty("executionRunnerId", out var runner) && (runner.ValueKind == JsonValueKind.Null || runner.ToString().Length == 0)
            ? "The server installed the app without a Runner, so it cannot run." : null;

    internal static string? DeploymentFailure(JsonElement deployment)
    {
        var status = Text(deployment, "status");
        var error = Text(deployment, "error");
        // A finished operation answers with its result, which says success:false and the reason in "message".
        var unsuccessful = deployment.ValueKind == JsonValueKind.Object && deployment.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False;
        if (error.Length == 0 && unsuccessful) error = Text(deployment, "message");
        return string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase) || unsuccessful || error.Length > 0 ? $"The deployment failed: {(error.Length > 0 ? error : "see the app page in Studio")}" : null;
    }

    private static JsonElement Pick(IReadOnlyList<JsonElement> entries, string id, string? sourceId)
    {
        var matches = entries.Where(entry => string.Equals(Text(entry, "id"), id, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException($"No catalog app with id '{id}'{(sourceId is null ? "" : $" in source {sourceId}")}. Run automaton catalog list."),
            _ => throw new InvalidOperationException($"More than one catalog source has '{id}': {string.Join(", ", matches.Select(m => Text(m, "sourceId")))}. Add --source <id>.")
        };
    }

    private static async Task<IReadOnlyList<JsonElement>> AllAsync(AutomatonApiClient client, string? search, string? category, string? source, bool installed, bool refresh = false)
    {
        var apps = new List<JsonElement>();
        for (var page = 1; page <= 100; page++)
        {
            var result = await client.GetCatalogPageAsync(search, category, source, installed, page, refresh: refresh && page == 1);
            if (result.TryGetProperty("unavailable", out var unavailable) && unavailable.ValueKind == JsonValueKind.True && apps.Count == 0)
                throw new InvalidOperationException(Text(result, "message") is { Length: > 0 } message ? message : "The catalog is not available right now.");
            var items = result.TryGetProperty("apps", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(item => item.Clone()).ToList() : [];
            apps.AddRange(items);
            if (items.Count == 0 || apps.Count >= (result.TryGetProperty("total", out var total) ? total.GetInt32() : 0)) break;
        }
        return apps;
    }

    internal static AutomatonApiClient Connect(ConfigService config)
    {
        var (server, apiKey) = config.RequireCredentials(directory: Directory.GetCurrentDirectory());
        return new AutomatonApiClient(server, apiKey);
    }

    internal static async Task RunAsync(bool asJson, Func<Task> action)
    {
        try { await action(); }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException or InvalidDataException or JsonException or TaskCanceledException)
        {
            if (asJson) CliJson.Write(new { success = false, error = exception.Message });
            else Console.Error.WriteLine($"Error: {exception.Message}");
            Environment.ExitCode = 1;
        }
    }

    internal static List<string> Strings(JsonElement item, string property)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(entry => entry.GetString() ?? "").Where(text => text.Length > 0).ToList() : [];

    internal static string Text(JsonElement item, string property)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : string.Empty;
}
