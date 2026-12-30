using Automaton.Api.Data;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json;

namespace Automaton.Api.Mcp;

/// <summary>
/// Read-only view of the caller's apps for the MCP endpoint. Every method goes through the services the CLI's API
/// endpoints use, so the caller sees what the same API key sees there. An app the caller cannot see is "not found".
/// Results carry no secret values, API keys or tokens.
/// </summary>
public sealed class AppMcpReader(
    AppsService apps,
    AppActionExecutionService executions,
    IApplicationEventService events,
    ApplicationDbContext db,
    ResourceAuthorizationService authorization,
    UserContextService users,
    AppFileStorageService storage,
    AppConnectionService connections,
    ConfigurationService configuration,
    Microsoft.Extensions.Options.IOptions<Automaton.Api.Config.PublishedAppsConfig>? publishedApps = null,
    AppOutputReader? appOutput = null)
{
    public const int MaxLogLines = 500;
    public const int DefaultLogLines = 100;
    private const int MaxDocChars = 40_000;
    private const int MaxActivityItems = 20;

    public const string NotFound = "App not found.";

    public async Task<object> ListAppsAsync(CancellationToken token)
        => (await apps.ListAsync(null, token)).Select(app => Summarize(app, publishedApps?.Value)).ToList();

    public async Task<object> StatusAsync(Guid appId, CancellationToken token)
    {
        var app = (await apps.ListAsync(null, token)).FirstOrDefault(item => item.Id == appId) ?? throw new KeyNotFoundException(NotFound);
        var (previousVersionServing, deployNote) = PreviousVersion(app);
        return new
        {
            app.Id, app.Name, app.Summary,
            state = app.IsPaused ? "paused" : app.LiveEnvironment?.Status ?? "Unassigned",
            app.IsPaused, app.PausedReason,
            version = app.LiveEnvironment?.LastSuccessfulDeploymentAtUtc,
            lastDeploymentError = app.LiveEnvironment?.LastDeploymentError,
            previousVersionServing, deployNote,
            runner = app.Runner is null ? null : new { app.Runner.Name, online = app.LiveEnvironment?.RunnerOnline },
            address = app.PublicUrl,
            url = AppMcpUrls.For(publishedApps?.Value, app.Id, app.PublicUrl, app.IsPublished),
            whoCanOpen = app.IsPublished ? "anyone with the link (published)" : "the people the app is shared with",
            app.ActionsOnly, app.LastActionRun, app.NextActionRunAtUtc, app.CanUpdate,
        };
    }

    /// <summary>
    /// True when the latest deploy failed (it has an error; a crashed app is Failed without one) but an earlier
    /// successful one is still running.
    /// </summary>
    public static bool PreviousVersionServing(bool paused, string? status, string? lastDeploymentError, DateTime? lastSuccessfulDeploymentAtUtc)
        => !paused && status == "Failed" && !string.IsNullOrEmpty(lastDeploymentError) && lastSuccessfulDeploymentAtUtc is not null;

    private static (bool Serving, string? Note) PreviousVersion(AppListItemDto app)
    {
        var env = app.LiveEnvironment;
        var serving = PreviousVersionServing(app.IsPaused, env?.Status, env?.LastDeploymentError, env?.LastSuccessfulDeploymentAtUtc);
        return (serving, serving ? "The last deploy failed; the previous version (deployed " + env!.LastSuccessfulDeploymentAtUtc!.Value.ToString("u") + ") is still serving." : null);
    }

    public async Task<object> ActivityAsync(Guid appId, CancellationToken token)
    {
        var app = (await apps.ListAsync(null, token)).FirstOrDefault(item => item.Id == appId) ?? throw new KeyNotFoundException(NotFound);
        var userId = users.GetUserId();
        object runs = Array.Empty<object>();
        string? runsNote = null;
        try
        {
            runs = (await executions.ListAsync(appId, userId, token)).Take(MaxActivityItems).Select(run => new
            {
                run.Id, action = run.ModuleKey, run.Status, run.TriggerType, run.ExitCode,
                run.FailureSummary, run.CreatedAtUtc, run.CompletedAtUtc,
            }).ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or KeyNotFoundException) { runsNote = "Runs are not visible to you."; }
        var recent = await events.GetEventsAsync(appId, new ApplicationEventQuery { Page = 1, PageSize = MaxActivityItems }, token);
        return new
        {
            runs, runsNote,
            events = recent.Items.Select(e => new { e.Level, e.Category, e.EventType, e.Message, e.CreatedAtUtc }).ToList(),
            lastDeploymentError = app.LiveEnvironment?.LastDeploymentError,
            lastSuccessfulDeploymentAtUtc = app.LiveEnvironment?.LastSuccessfulDeploymentAtUtc,
        };
    }

    public async Task<object> LogsAsync(Guid appId, Guid? runId, int? lines, CancellationToken token)
    {
        _ = (await apps.ListAsync(null, token)).FirstOrDefault(item => item.Id == appId) ?? throw new KeyNotFoundException(NotFound);
        var count = Math.Clamp(lines ?? DefaultLogLines, 1, MaxLogLines);
        var userId = users.GetUserId();
        // A long-running app has no runs; its own output is the same container output Studio shows.
        var output = runId is null && appOutput is not null ? await appOutput.ReadAsync(appId, userId, count, token) : null;
        try
        {
            var id = runId ?? (await executions.ListAsync(appId, userId, token)).FirstOrDefault()?.Id;
            if (id is null)
                return output is { Available: true }
                    ? (object)new { available = true, message = "This app has no runs; appOutput is its own output.", appOutput = output }
                    : new { available = false, message = "This app has no runs with logs yet.", appOutput = output };
            var artifact = await executions.ReadArtifactAsync(appId, id.Value, userId, result: false, token);
            if (!artifact.Available || artifact.Content is null) return new { runId = id, available = false, message = artifact.Message ?? "Logs are not available.", appOutput = output };
            var tail = artifact.Content.Split('\n').TakeLast(count).Select(line => line.Length > AppOutputReader.MaxLineChars ? line[..AppOutputReader.MaxLineChars] : line);
            return new { runId = id, available = true, lines = tail.ToList(), appOutput = output };
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or KeyNotFoundException) { throw new KeyNotFoundException(NotFound); }
    }

    public async Task<object> DocsAsync(Guid appId, CancellationToken token)
    {
        var userId = users.GetUserId();
        // Same rule as the source browser: the people who manage the app and system administrators.
        if (!await authorization.CanUpdateAppAsync(appId, userId, token) && !await authorization.IsSystemAdministratorAsync(userId, token))
            throw new KeyNotFoundException(NotFound);
        if (!await db.WebApps.AnyAsync(app => app.Id == appId && app.DeletionClaimId == null, token))
            throw new KeyNotFoundException(NotFound);
        var owner = await db.WebAppUsers.Where(link => link.WebAppId == appId).OrderBy(link => link.UserId)
            .Select(link => (Guid?)link.UserId).FirstOrDefaultAsync(token) ?? throw new KeyNotFoundException(NotFound);
        var bytes = await storage.ReadSourceFileBytesAsync(owner, appId, "README.md");
        if (bytes is null) return new { available = false, message = "This app has no README.md." };
        var text = Encoding.UTF8.GetString(bytes);
        return new { available = true, readme = text.Length > MaxDocChars ? text[..MaxDocChars] : text };
    }

    public async Task<object> ConnectionsAsync(Guid appId, CancellationToken token)
    {
        AppConnectionsState state;
        try { state = await connections.GetAsync(appId, token); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or KeyNotFoundException) { throw new KeyNotFoundException(NotFound); }
        return new
        {
            canUse = state.CanUse.Select(Describe).ToList(),
            usedBy = state.UsedBy.Select(Describe).ToList(),
            note = "A person decides in Studio, on the Connections tab of the app that is used. summary and cannot are written by that app's author; the paths are what Automaton enforces.",
        };
    }

    private object Describe(AppConnectionView view) => new
    {
        view.Name, view.Status,
        app = new { view.App.Id, view.App.Name },
        provider = view.Provider is null ? null : new { view.Provider.Id, view.Provider.Name, view.Provider.Available },
        view.WantedApp, view.Offer, view.Summary, view.Cannot,
        allowedPaths = view.Allowed, waitingPaths = view.Waiting, rejectedPaths = view.Declined,
        view.NeedsAdministrator, view.LastUsedAtUtc,
        choices = view.Choices.Select(choice => new { choice.Id, choice.Name }).ToList(),
        studio = AppMcpManager.StudioLink(configuration.WebsiteUrl, (view.Provider ?? view.App).Id) is { } link ? $"{link}?view=connections" : null,
    };

    private static object Summarize(AppListItemDto app, Automaton.Api.Config.PublishedAppsConfig? config) => new
    {
        app.Id, app.Name, app.Summary,
        state = app.IsPaused ? "paused" : app.LiveEnvironment?.Status ?? "Unassigned",
        address = app.PublicUrl, url = AppMcpUrls.For(config, app.Id, app.PublicUrl, app.IsPublished), app.IsPublished, app.UpdatedAtUtc,
    };
}
