using System.Text.Json;
using Automaton.Cli.Models;
using Automaton.Core.Enums;
using Spectre.Console;

namespace Automaton.Cli.Services;

public sealed class DeploymentTargetService(ConfigService config)
{
    public async Task<(string AppName, IReadOnlyList<DeploymentTargetInfo> Targets)> ListAsync(
        string directory,
        string? environmentName = null,
        CancellationToken cancellationToken = default)
    {
        var (client, appId, appName) = CreateClient(directory, environmentName);
        using (client)
        {
            return (
                appName,
                await client.ListDeploymentTargetsAsync(appId, cancellationToken));
        }
    }

    public async Task<DeploymentTargetInfo> ResolveAsync(
        string directory,
        string? slug,
        string? environmentName = null,
        CancellationToken cancellationToken = default)
    {
        var (_, targets) = await ListAsync(directory, environmentName, cancellationToken);
        return Select(targets, slug);
    }

    public static DeploymentTargetInfo Select(
        IReadOnlyList<DeploymentTargetInfo> targets,
        string? slug)
    {
        var normalized = slug?.Trim().ToLowerInvariant();
        var target = string.IsNullOrWhiteSpace(normalized)
            ? targets.SingleOrDefault(candidate => candidate.IsDefault)
            : targets.SingleOrDefault(candidate =>
                string.Equals(candidate.Slug, normalized, StringComparison.OrdinalIgnoreCase));
        if (target != null)
        {
            return target;
        }

        var available = targets.Count == 0
            ? "(none)"
            : string.Join(", ", targets.Select(candidate =>
                candidate.IsDefault ? $"{candidate.Slug} (Live)" : candidate.Slug));
        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(normalized)
                ? $"This app has no Live environment. Available environments: {available}."
                : $"Environment '{normalized}' was not found. Available environments: {available}.");
    }

    public static IReadOnlyList<DeploymentTargetInfo> GetDeployableTargets(
        IReadOnlyList<DeploymentTargetInfo> targets) => targets
        .Where(IsDeployable)
        .ToList();

    public static bool IsDeployable(DeploymentTargetInfo environment) =>
        environment.Status != "Deploying" &&
        (environment.Runner is null && environment.IsDefault || environment.Runner is { IsOnline: true });

    public static void EnsureDeployable(DeploymentTargetInfo environment)
    {
        if (!IsDeployable(environment))
        {
            throw new InvalidOperationException($"Environment '{environment.Slug}' is not deployable in its current state ({environment.Status}).");
        }
    }

    public static DeploymentTargetInfo SelectEnvironment(
        IReadOnlyList<DeploymentTargetInfo> environments,
        string? slug,
        bool nonInteractive)
    {
        if (!string.IsNullOrWhiteSpace(slug)) return Select(environments, slug);
        if (environments.Count == 1) return environments[0];
        if (environments.Count == 0) throw new InvalidOperationException("This app has no environments.");
        if (nonInteractive)
        {
            var slugs = string.Join(", ", environments.Select(environment => environment.Slug));
            throw new InvalidOperationException($"Multiple environments are available. Specify one explicitly: {slugs}.");
        }
        var labels = environments.Select(Format).ToList();
        var prompt = new SelectionPrompt<string>().AddChoices(labels);
        prompt.Title = "Select an environment";
        return environments[labels.IndexOf(AnsiConsole.Prompt(prompt))];
    }

    public static DeploymentTargetInfo SelectForDeploy(
        IReadOnlyList<DeploymentTargetInfo> targets,
        string? slug,
        bool nonInteractive)
    {
        if (!string.IsNullOrWhiteSpace(slug))
        {
            var explicitEnvironment = Select(targets, slug);
            EnsureDeployable(explicitEnvironment);
            return explicitEnvironment;
        }

        var deployable = GetDeployableTargets(targets);
        if (deployable.Count == 1)
        {
            return deployable[0];
        }
        if (deployable.Count == 0)
        {
            throw new InvalidOperationException("This app has no deployable environments.");
        }
        if (nonInteractive)
        {
            var commands = string.Join(", ", deployable.Select(target => $"automaton deploy {target.Slug}"));
            throw new InvalidOperationException($"Multiple deployable environments are available. Choose one explicitly: {commands}.");
        }

        var labels = deployable.Select(Format).ToList();
        var prompt = new SelectionPrompt<string>()
            .AddChoices(labels);
        prompt.Title = "Select an environment";
        var selected = Spectre.Console.AnsiConsole.Prompt(prompt);
        return deployable[labels.IndexOf(selected)];
    }

    public static string Format(DeploymentTargetInfo target)
    {
        var destination = FormatDestination(target.Runner);
        var status = target.Runner is { IsOnline: false } ? "Runner offline" : target.Status;
        return $"{target.Name} ({target.Slug}) · {(target.IsDefault ? "Live" : "Additional")} · {destination} · {status}";
    }

    public static string FormatDestination(DeploymentTargetRunnerInfo? runner) =>
        runner is null ? "No runtime assigned" : "Machine Management Runner";

    public async Task<DeploymentTargetInfo> AddAsync(
        string directory,
        string slug,
        string? runnerReference,
        string? environmentName = null,
        CancellationToken cancellationToken = default)
    {
        var (client, appId, _) = CreateClient(directory, environmentName);
        using (client)
        {
            var runner = string.IsNullOrWhiteSpace(runnerReference)
                ? null
                : await ResolveRunnerForAppAsync(client, appId, runnerReference, cancellationToken);
            var normalizedSlug = slug.Trim().ToLowerInvariant();
            return await client.CreateDeploymentTargetAsync(
                appId,
                normalizedSlug,
                normalizedSlug,
                runner,
                cancellationToken);
        }
    }

    public async Task<DeploymentTargetInfo> AssignRunnerAsync(
        string directory,
        DeploymentTargetInfo target,
        string runnerReference,
        string? environmentName = null,
        CancellationToken cancellationToken = default,
        bool cleanupRuntime = false,
        bool abandonOfflineRuntime = false)
    {
        var (client, appId, _) = CreateClient(directory, environmentName);
        using (client)
        {
            var runner = await ResolveRunnerForAppAsync(
                client, appId, runnerReference, cancellationToken);
            await client.AssignDeploymentTargetRunnerAsync(
                appId, target.Id, runner, cleanupRuntime, ct: cancellationToken, abandonOfflineRuntime: abandonOfflineRuntime);
        }
        return await ResolveAsync(directory, target.Slug, environmentName, cancellationToken);
    }

    public async Task<DeploymentTargetInfo> ClearRunnerAsync(
        string directory,
        DeploymentTargetInfo target,
        string? environmentName = null,
        CancellationToken cancellationToken = default,
        bool cleanupRuntime = false,
        bool abandonOfflineRuntime = false)
    {
        var (client, appId, _) = CreateClient(directory, environmentName);
        using (client)
        {
            await client.AssignDeploymentTargetRunnerAsync(
                appId, target.Id, null, cleanupRuntime, ct: cancellationToken, abandonOfflineRuntime: abandonOfflineRuntime);
        }
        return await ResolveAsync(directory, target.Slug, environmentName, cancellationToken);
    }

    public async Task<DeploymentTargetInfo> AssignOnlyAvailableRunnerAsync(
        string directory,
        DeploymentTargetInfo target,
        string? environmentName = null,
        CancellationToken cancellationToken = default)
    {
        var (client, appId, _) = CreateClient(directory, environmentName);
        using (client)
        {
            // List Runners in the app's own scope: the server only accepts a Runner visible there.
            var app = await client.GetAppAsync(appId, cancellationToken);
            var projectId = app.TryGetProperty("projectId", out var project) && project.ValueKind == JsonValueKind.String
                ? project.GetString()
                : null;
            var runnerId = SelectOnlyAvailableRunnerId(await client.ListRunnersAsync(projectId, cancellationToken));
            await client.AssignDeploymentTargetRunnerAsync(
                appId, target.Id, runnerId, ct: cancellationToken);
        }
        return await ResolveAsync(directory, target.Slug, environmentName, cancellationToken);
    }

    // A Runner is chosen automatically only when the choice is unambiguous: exactly one
    // online Machine Management Runner that can execute applications.
    public static string SelectOnlyAvailableRunnerId(JsonElement runners)
    {
        var available = runners.ValueKind == JsonValueKind.Array
            ? runners.EnumerateArray().Where(IsAvailableForApplications).ToList()
            : [];
        return available.Count switch
        {
            1 => available[0].GetProperty("id").GetString()!,
            0 => throw new InvalidOperationException(
                "This app has no assigned Runner and no online Machine Management Runner is available to it. " +
                "Install or start one in Studio under Runners, then deploy again. For an app in a team project, a personal Runner " +
                "is used only after you share it with the project: automaton project runners add <runner> --project <project>. " +
                "That lets every project member deploy to it."),
            _ => throw new InvalidOperationException(
                "This app has no assigned Runner and several online Runners are available. " +
                "Choose one with 'automaton set-runner <runner>' or 'automaton deploy --runner <runner>'.")
        };
    }

    // "status" is derived from connection and heartbeat, matching the server's readiness check.
    // Retired per-user Hosted Runners are listed but can no longer run apps.
    private static bool IsAvailableForApplications(JsonElement runner)
        => IsString(runner, "status", "Online")
           && !(runner.TryGetProperty("isHostedRunner", out var hosted) && hosted.ValueKind == JsonValueKind.True)
           && runner.TryGetProperty("canExecuteApplications", out var canExecute)
           && canExecute.ValueKind == JsonValueKind.True
           && runner.TryGetProperty("applicationProfile", out var profile)
           && profile.ValueKind == JsonValueKind.String
           && RunnerApplicationProfiles.TryNormalize(profile.GetString(), out _);

    private static bool IsString(JsonElement value, string property, string expected)
        => value.TryGetProperty(property, out var text)
           && text.ValueKind == JsonValueKind.String
           && string.Equals(text.GetString(), expected, StringComparison.OrdinalIgnoreCase);

    public async Task RemoveAsync(
        string directory,
        string slug,
        string? environmentName = null,
        CancellationToken cancellationToken = default)
    {
        var target = await ResolveAsync(directory, slug, environmentName, cancellationToken);
        var (client, appId, _) = CreateClient(directory, environmentName);
        using (client)
        {
            await client.DeleteDeploymentTargetAsync(appId, target.Id, cancellationToken);
        }
    }

    public async Task DefaultAsync(
        string directory,
        string slug,
        string? environmentName = null,
        CancellationToken cancellationToken = default)
    {
        var target = await ResolveAsync(directory, slug, environmentName, cancellationToken);
        var (client, appId, _) = CreateClient(directory, environmentName);
        using (client)
        {
            await client.MakeDeploymentTargetDefaultAsync(appId, target.Id, cancellationToken);
        }
    }

    private (AutomatonApiClient Client, string AppId, string AppName) CreateClient(
        string directory,
        string? environmentName)
    {
        var project = config.TryLoadProjectConfig(directory)
            ?? throw new InvalidOperationException("automaton.json was not found.");
        var resolved = config.ResolveContext(project, directory, environmentName);
        if (string.IsNullOrWhiteSpace(resolved.AppId))
        {
            throw new InvalidOperationException("The project is not linked to an Automaton app.");
        }
        if (string.IsNullOrWhiteSpace(resolved.Server) || string.IsNullOrWhiteSpace(resolved.ApiKey))
        {
            throw new InvalidOperationException("Automaton server credentials are not configured.");
        }
        return (
            new AutomatonApiClient(resolved.Server, resolved.ApiKey),
            resolved.AppId,
            project.Name ?? resolved.AppId);
    }

    // A project app can only use Runners shared with its project. Say so, and how to share one, instead of
    // reporting a personal Runner as missing or letting the server refuse it.
    private static async Task<string> ResolveRunnerForAppAsync(
        AutomatonApiClient client,
        string appId,
        string runnerReference,
        CancellationToken cancellationToken)
    {
        var app = await client.GetAppAsync(appId, cancellationToken);
        var projectId = app.TryGetProperty("projectId", out var project) && project.ValueKind == JsonValueKind.String
            ? project.GetString()
            : null;
        if (projectId == null) return await ResolveRunnerAsync(client, runnerReference, null, cancellationToken);
        try
        {
            return await ResolveRunnerAsync(client, runnerReference, projectId, cancellationToken);
        }
        catch (InvalidOperationException notFound) when (notFound.Message.Contains("was not found", StringComparison.Ordinal))
        {
            if (!await IsPersonalRunnerAsync(client, runnerReference, cancellationToken)) throw;
            throw new InvalidOperationException(
                $"Runner '{runnerReference}' is your personal Runner and is not shared with this app's project. " +
                $"Sharing it lets every project member deploy to it, so it is not done automatically. " +
                $"To share it: automaton project runners add {runnerReference} --project {projectId}");
        }
    }

    private static async Task<bool> IsPersonalRunnerAsync(AutomatonApiClient client, string reference, CancellationToken cancellationToken)
    {
        try { await ResolveRunnerAsync(client, reference, null, cancellationToken); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private static async Task<string> ResolveRunnerAsync(
        AutomatonApiClient client,
        string runnerReference,
        string? projectId,
        CancellationToken cancellationToken)
    {
        var runners = await client.ListRunnersAsync(projectId, cancellationToken);
        var matches = runners.ValueKind == System.Text.Json.JsonValueKind.Array
            ? runners.EnumerateArray()
                .Where(runner =>
                {
                    var id = runner.TryGetProperty("id", out var idProperty)
                        ? idProperty.GetString()
                        : null;
                    var name = runner.TryGetProperty("name", out var nameProperty)
                        ? nameProperty.GetString()
                        : null;
                    return string.Equals(id, runnerReference, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(name, runnerReference, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(
                               ToSlug(name),
                               runnerReference.Trim().ToLowerInvariant(),
                               StringComparison.Ordinal);
                })
                .ToList()
            : [];
        if (matches.Count == 0)
        {
            throw new InvalidOperationException(
                $"Runner '{runnerReference}' was not found. Run 'automaton runners' to list available Runners.");
        }
        if (matches.Count > 1)
        {
            throw new InvalidOperationException(
                $"Several Runners match '{runnerReference}'. Use the Runner ID.");
        }
        var match = matches[0];
        return match.GetProperty("id").GetString()!;
    }

    private static string? ToSlug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var slug = new string(value.Trim().ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray());
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }
        return slug.Trim('-');
    }
}
