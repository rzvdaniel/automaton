using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Automaton.Api.Services;

/// <summary>What changes if the owner updates an installed catalog app to the commit its catalog pins today.</summary>
public sealed record AppCatalogUpdateModel(
    bool Available,
    string? InstalledCommit,
    string? LatestCommit,
    string? CompareUrl,
    bool Edited,
    IReadOnlyList<string> NewSecrets,
    IReadOnlyList<string> NewSettings,
    IReadOnlyList<string> NewPermissions,
    bool DeployFailed = false,
    string? DeployError = null,
    string? RunningCommit = null,
    bool HasPreviousVersion = false,
    IReadOnlyList<CatalogEditedFile>? EditedFiles = null,
    bool EditsMatchLatest = false,
    bool Paused = false,
    // Whether the newest version could be read; null when there is nothing to check.
    bool? Checked = null, string? CheckError = null);

/// <summary>One file the owner changed against the installed catalog version. Diff is null for binary or very large files.</summary>
public sealed record CatalogEditedFile(string Path, string Status, bool Binary, string? Diff);

public sealed class AppCatalogUpdateRequest
{
    /// <summary>Required when the app's files were edited after the install: the update replaces those changes.</summary>
    public bool ConfirmEdited { get; set; }

    /// <summary>The commit the person was shown. The installed one retries its failed deploy, without asking GitHub.</summary>
    public string? Commit { get; set; }

    /// <summary>Create the default schedules the new version declares and the app lacks. Clients that plan schedules themselves (the CLI) send false.</summary>
    public bool CreateSchedules { get; set; } = true;
}

public sealed class AppCatalogPauseRequest
{
    /// <summary>True keeps the owner's version (no update is offered); false resumes catalog updates.</summary>
    public bool Paused { get; set; }
}

/// <summary>
/// Updates an app installed from a catalog to the commit that catalog pins now. The owner asks for it; nothing runs by itself.
/// The files are replaced and the app is redeployed the way "Deploy" does, so the data folder, setting values, secrets,
/// sharing and schedules stay as they are, and a permission the new version adds waits for administrator approval.
/// </summary>
public sealed partial class AppCatalogUpdateService(
    ApplicationDbContext dbContext,
    AppsService appsService,
    UserContextService userContextService,
    ResourceAuthorizationService authorizationService,
    AppFileStorageService fileStorageService,
    AppCatalogService catalog,
    AppCatalogInstallService installer,
    AppCatalogBackfillService backfill,
    AppVersionService versions,
    StoredSourceDeploymentService deployment,
    ActionScheduleService schedules,
    ILogger<AppCatalogUpdateService> logger,
    Services.Interfaces.IAuditEventService auditEventService,
    IMemoryCache cache,
    AppSecretService? secrets = null) : IGitAppUpdater
{
    // The Overview asks on every visit and the answer needs two downloads, so it is kept for a few minutes.
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    /// <exception cref="KeyNotFoundException">The app does not exist for this user.</exception>
    public async Task<AppCatalogUpdateModel> GetAsync(Guid appId, CancellationToken cancellationToken, bool refresh = false)
    {
        var model = await GetAsync(appId, fresh: false, cancellationToken, refresh);
        if (model.EditedFiles is not { Count: > 0 }) return model;
        // Diffs show the owner's source (it may hold pasted keys): only people who can update the app see them, like the source viewer.
        var userId = userContextService.GetUserId();
        if (await authorizationService.CanUpdateAppAsync(appId, userId, cancellationToken) || await authorizationService.IsSystemAdministratorAsync(userId, cancellationToken))
            return model;
        return WithoutDiffs(model);
    }

    /// <summary>With refresh, the catalog is read again first (at most once a minute per source) so a pin changed minutes ago is seen.</summary>
    private async Task<AppCatalogUpdateModel> GetAsync(Guid appId, bool fresh, CancellationToken cancellationToken, bool refresh = false)
    {
        var (app, ownerId, source) = await FindAsync(appId, cancellationToken);
        if (source is null) return None(app.InstalledFromCommit);
        if (app.CatalogUpdatesPaused) return None(source.Commit) with { Paused = true };
        var (failure, hasDeployed) = await DeployStateAsync(dbContext, appId, cancellationToken);
        // Apps deployed before DeployedFromCommit existed have no recorded commit: say "previous version", never guess one.
        var running = app.DeployedFromCommit;
        var (pinned, unread) = await catalog.FindPinnedAsync(source.Repo, source.Folder, cancellationToken, refresh);
        var token = pinned is null ? await StoredTokenAsync(appId, cancellationToken) : null;
        var (latest, unreachable) = pinned is not null ? (pinned.Commit, null)
            : await NewestOrRetryAsync(source, token, fresh || refresh, retryable: !fresh && failure is not null, cancellationToken);
        // The last deploy failed: the app still runs the previous version, so it is not up to date, and an update retries the deploy.
        if (latest is null || latest == source.Commit)
            return NothingNewer(source.Commit, failure) with { RunningCommit = running, HasPreviousVersion = hasDeployed, Checked = WasChecked(pinned is not null, latest, source, unread || unreachable is not null), CheckError = unreachable };
        // The edited flag changes when the app's files do, so the key includes their fingerprint (#1149).
        var key = $"catalog-update:{appId}:{source.Commit}:{latest}:{SourceFingerprint(fileStorageService.GetAppSourceDirectoryPath(ownerId, appId))}";
        if (!fresh && cache.TryGetValue(key, out AppCatalogUpdateModel? cached) && cached is not null) return WithDeploy(cached, failure, running, hasDeployed);
        var model = await CompareAsync(app, ownerId, source, pinned is null ? new GitAppSource(source.Repo, source.Folder, latest!) : Target(pinned), token, cancellationToken);
        cache.Set(key, model, CacheFor);
        return WithDeploy(model, failure, running, hasDeployed);
    }

    /// <summary>A failed deploy can be retried without GitHub, so then an outage does not hide it.</summary>
    private async Task<(string? Commit, string? Unreachable)> NewestOrRetryAsync(GitAppSource source, string? token, bool refresh, bool retryable, CancellationToken cancellationToken)
    {
        try { return (await NewestAsync(source, token, cancellationToken, refresh), null); }
        catch (Exception exception) when (retryable && !cancellationToken.IsCancellationRequested
            && exception is ArgumentException or HttpRequestException or OperationCanceledException)
        {
            return (null, exception is ArgumentException ? exception.Message : "GitHub could not be reached.");
        }
    }

    internal static AppCatalogUpdateModel WithDeploy(AppCatalogUpdateModel model, string? failure, string? running, bool hasDeployed) =>
        model with { DeployFailed = failure is not null, DeployError = failure, RunningCommit = running, HasPreviousVersion = hasDeployed };

    /// <summary>The reason of the app's last deploy when the live target is Failed and that deploy failed (else null), and whether a deploy ever succeeded.</summary>
    internal static async Task<(string? Error, bool HasDeployed)> DeployStateAsync(ApplicationDbContext dbContext, Guid appId, CancellationToken cancellationToken)
    {
        var target = await dbContext.AppDeploymentTargets.AsNoTracking()
            .Where(t => t.WebAppId == appId && t.IsDefault)
            .Select(t => new { t.Status, t.LastSuccessfulDeploymentAt })
            .FirstOrDefaultAsync(cancellationToken);
        var hasDeployed = target?.LastSuccessfulDeploymentAt is not null;
        if (target?.Status != DeploymentTargetStatus.Failed) return (null, hasDeployed);
        var latest = await dbContext.DeploymentOperations.AsNoTracking()
            .Where(o => o.WebAppId == appId && (o.TargetSlug == null ||
                dbContext.AppDeploymentTargets.Any(t => t.WebAppId == appId && t.IsDefault && t.Slug == o.TargetSlug)))
            .OrderByDescending(o => o.CreatedAtUtc)
            .Select(o => new { o.Status, o.ErrorMessage })
            .FirstOrDefaultAsync(cancellationToken);
        return (latest?.Status == DeploymentOperationStatuses.Failed ? latest.ErrorMessage ?? "The deploy failed." : null, hasDeployed);
    }

    /// <summary>Changes whenever a file of the app is added, removed, resized or rewritten.</summary>
    internal static string SourceFingerprint(string directory)
    {
        if (!Directory.Exists(directory)) return "none";
        long count = 0, length = 0, newest = 0;
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                count++;
                length += file.Length;
                newest = Math.Max(newest, file.LastWriteTimeUtc.Ticks);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "unreadable-" + Guid.NewGuid().ToString("N"); // files changed during the scan: never reuse a cached answer
        }
        return $"{count}-{length}-{newest}";
    }

    /// <summary>The source to update to: the same repository and folder, or where the app moved to.</summary>
    private static GitAppSource Target(AppCatalogService.PinnedApp pinned) => new(pinned.Repo, pinned.Folder, pinned.Commit);

    /// <summary>Where the update comes from, read again right before it is applied.</summary>
    internal async Task<GitAppSource> CurrentTargetAsync(GitAppSource installed, string expectedCommit, string? token, CancellationToken cancellationToken)
    {
        var pinned = await catalog.PinnedAsync(installed.Repo, installed.Folder, cancellationToken);
        if (pinned is null && await NewestAsync(installed, token, cancellationToken, refresh: true) is { } newest)
            return new GitAppSource(installed.Repo, installed.Folder, newest);
        return pinned?.Commit == expectedCommit ? Target(pinned) : throw new InvalidOperationException("The catalog changed while updating. Try again.");
    }

    /// <summary>Null when the app has neither a token nor a branch: it came from a catalog that is gone or unreachable, so nothing newer is known.</summary>
    private async Task<string?> NewestAsync(GitAppSource source, string? token, CancellationToken cancellationToken, bool refresh)
    {
        if (AppCatalogInstallService.IsExactCommit(source.Branch) || token is null && source.Branch is null) return null;
        var branch = source.Branch ?? "HEAD";
        // Without a token GitHub allows 60 questions an hour for the whole server.
        var key = $"git-newest:{source.Repo}:{branch}";
        if (token is null && cache.TryGetValue(key, out (string? Commit, DateTime At) known)
            && (!refresh || (known.Commit is not null && known.At > DateTime.UtcNow.AddMinutes(-1)))) return known.Commit;
        try
        {
            var newest = await installer.ResolveCommitAsync(source.Repo, branch, token, cancellationToken);
            if (token is null) cache.Set(key, ((string?)newest, DateTime.UtcNow), CacheFor);
            return newest;
        }
        catch (Exception exception) when (token is null && !refresh && exception is (ArgumentException or HttpRequestException))
        {
            cache.Set(key, ((string?)null, DateTime.UtcNow), CacheFor);
            return null;
        }
        catch (ArgumentException exception) when (source.Branch is not (null or "HEAD"))
        {
            throw new ArgumentException($"{exception.Message} This app follows the branch '{source.Branch}'; if that branch is gone, install the app again from another one.", exception);
        }
    }

    private async Task<AppCatalogUpdateModel> CompareAsync(WebApp app, Guid ownerId, GitAppSource source, GitAppSource target, string? token, CancellationToken cancellationToken)
    {
        var appId = app.Id;

        using var installed = await installer.DownloadAsync(source, cancellationToken, token);
        using var newer = await installer.DownloadAsync(target, cancellationToken, token);
        var current = ApplicationContractSerialization.Deserialize(app.ApplicationContractJson);
        var next = AppCatalogInstallService.ReadManifest(newer, target).Application;
        var moved = !string.Equals(source.Repo, target.Repo, StringComparison.OrdinalIgnoreCase);
        var directory = fileStorageService.GetAppSourceDirectoryPath(ownerId, appId);
        var files = EditedFiles(installed, source, directory);
        var edited = !Directory.Exists(directory) || files.Count > 0;
        // The owner's files already are the new version (a branch build of what merged): nothing would be lost (#1956).
        var matchesLatest = edited && !IsEdited(newer, target, directory);
        return new AppCatalogUpdateModel(true, source.Commit, target.Commit,
            moved ? null : $"https://github.com/{source.Repo}/compare/{source.Commit}...{target.Commit}",
            edited && !matchesLatest,
            Added(current.Secrets.Select(x => x.Name), next.Secrets.Select(x => x.Name)),
            Added(current.Settings.Select(x => x.Name), next.Settings.Select(x => x.Name)),
            Added(current.Permissions, next.Permissions),
            EditedFiles: matchesLatest ? [] : files, EditsMatchLatest: matchesLatest, Checked: true);
    }

    /// <exception cref="KeyNotFoundException">The app does not exist for this user.</exception>
    /// <exception cref="UnauthorizedAccessException">The user cannot update the app.</exception>
    public async Task SetPausedAsync(Guid appId, bool paused, CancellationToken cancellationToken)
    {
        var userId = userContextService.GetUserId();
        await FindAsync(appId, cancellationToken);
        if (!await authorizationService.CanUpdateAppAsync(appId, userId, cancellationToken))
            throw new UnauthorizedAccessException("You do not have permission to change this app.");
        var entity = await dbContext.WebApps.FirstAsync(x => x.Id == appId, cancellationToken);
        entity.CatalogUpdatesPaused = paused;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <exception cref="KeyNotFoundException">The app does not exist for this user.</exception>
    /// <exception cref="UnauthorizedAccessException">The user cannot update the app.</exception>
    /// <exception cref="InvalidOperationException">There is no update, or the edited files were not confirmed.</exception>
    public async Task<DeploymentOperationResponse> UpdateAsync(Guid appId, AppCatalogUpdateRequest request, CancellationToken cancellationToken)
    {
        var userId = userContextService.GetUserId();
        var (app, ownerId, source) = await FindAsync(appId, cancellationToken);
        if (!await authorizationService.CanUpdateAppAsync(appId, userId, cancellationToken))
            throw new UnauthorizedAccessException("You do not have permission to update this app.");
        if (source is not null && request.Commit == source.Commit)
        {
            await RequireRetryAsync(app, cancellationToken);
            return await deployment.AcceptAsync(appId, userId, ownerId, null, false, cancellationToken);
        }
        var update = await GetAsync(appId, fresh: true, cancellationToken);
        RequireUpdate(update, source, request);

        // Same commit as installed: the files are in place and only the deploy failed, so retry it.
        if (update.LatestCommit == source!.Commit)
            return request.Commit is not null ? throw new InvalidOperationException("The newest version changed since you looked. Nothing was changed. Check for updates again.") : await deployment.AcceptAsync(appId, userId, ownerId, null, false, cancellationToken);

        var token = await StoredTokenAsync(appId, cancellationToken);
        var target = await CurrentTargetAsync(source, update.LatestCommit!, token, cancellationToken);
        await SaveEditsAsync(update, appId, userId, target.Commit);
        List<ApplicationScheduleDeclaration> declared = [];
        using (var package = await installer.DownloadAsync(target, cancellationToken, token))
        {
            declared = AppCatalogInstallService.ReadManifest(package, target).Application.Schedules;
            await ReplaceFilesAsync(appId, ownerId, target, package, cancellationToken);
        }

        var entity = await dbContext.WebApps.FirstAsync(x => x.Id == appId, cancellationToken);
        entity.InstalledFromRepo = target.Repo;
        entity.InstalledFromFolder = target.Folder;
        entity.InstalledFromCommit = target.Commit;
        var pinned = await catalog.PinnedAsync(target.Repo, target.Folder, cancellationToken);
        if (pinned?.IconUrl is not null && (string.IsNullOrWhiteSpace(entity.ThumbnailUrl) || catalog.IsCatalogAssetUrl(entity.ThumbnailUrl)))
            entity.ThumbnailUrl = pinned.IconUrl;
        entity.Updated = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        await auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            Action = AuditActions.InstalledFromSource,
            EntityType = AuditEntityTypes.App,
            EntityId = appId,
            EventType = AuditEventTypes.AppInstalledFromSource,
            Message = $"App '{entity.Name}' was updated from {source.Repo} to {target.Commit[..7]}" + (target.Repo == source.Repo ? "" : $" ({target.Repo})"),
            Outcome = AuditOutcomes.Success,
            ActorUserId = userId,
            Metadata = new { source.Repo, source.Folder, From = source.Commit, To = target.Commit, ToRepo = target.Repo, ToFolder = target.Folder }
        });
        if (request.CreateSchedules) await CreateMissingSchedulesAsync(entity, declared, userId, cancellationToken);
        return await deployment.AcceptAsync(appId, userId, ownerId, null, false, cancellationToken);
    }

    private async Task ReplaceFilesAsync(Guid appId, Guid ownerId, GitAppSource target, System.IO.Compression.ZipArchive package, CancellationToken cancellationToken, bool keepIgnoreFile = true)
    {
        // Extract next to the app first and swap only when that worked, so a failed download or extract leaves the
        // installed files as they were.
        var directory = Path.GetFullPath(fileStorageService.GetAppSourceDirectoryPath(ownerId, appId)).TrimEnd(Path.DirectorySeparatorChar);
        var staging = $"{directory}.update-{Guid.NewGuid():N}";
        var previous = $"{directory}.previous-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(staging);
            await AppCatalogInstallService.ExtractAsync(package, target, staging, cancellationToken);
            KeepServerWrittenFiles(directory, staging, keepIgnoreFile);
            if (Directory.Exists(directory)) Directory.Move(directory, previous);
            Directory.Move(staging, directory);
        }
        catch
        {
            if (!Directory.Exists(directory) && Directory.Exists(previous)) Directory.Move(previous, directory);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            throw;
        }
        if (Directory.Exists(previous)) Directory.Delete(previous, true);
    }

    private async Task RequireRetryAsync(WebApp app, CancellationToken cancellationToken)
    {
        if (app.CatalogUpdatesPaused) throw new InvalidOperationException(PausedText);
        if ((await DeployStateAsync(dbContext, app.Id, cancellationToken)).Error is null)
            throw new InvalidOperationException("The last deploy of this version did not fail, so there is nothing to retry.");
    }

    private const string PausedText = "Updates are stopped for this app because you kept your version. Resume catalog updates first.";

    private static void RequireUpdate(AppCatalogUpdateModel update, GitAppSource? source, AppCatalogUpdateRequest request)
    {
        if (update.Paused) throw new InvalidOperationException(PausedText);
        if (!update.Available || source is null) throw new InvalidOperationException("This app has no update.");
        if (update.Edited && !request.ConfirmEdited)
            throw new InvalidOperationException("This app was edited after it was installed. Confirm that the update replaces your changes.");
    }

    /// <summary>The owner's edits are about to be replaced: keep them first as a saved version.</summary>
    private async Task SaveEditsAsync(AppCatalogUpdateModel update, Guid appId, Guid userId, string commit)
    {
        if (update.Edited)
            await versions.CreateSnapshotAsync(appId, userId, AppVersionTrigger.ManualSave, summary: $"Your edits before updating to {commit[..7]}");
    }

    /// <summary>The updated files are in place, so the declared Actions resolve; a schedule that cannot be created is logged and does not undo the update.</summary>
    private async Task CreateMissingSchedulesAsync(WebApp app, List<ApplicationScheduleDeclaration> declared, Guid userId, CancellationToken cancellationToken)
    {
        if (declared.Count == 0) return;
        var existing = await dbContext.ActionSchedules.AsNoTracking().Where(x => x.ApplicationId == app.Id).ToListAsync(cancellationToken);
        foreach (var request in MissingSchedules(app.Id, app.Name, declared, existing))
        {
            try { await schedules.CreateAsync(request, userId, false, cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Default schedule {Schedule} of app {AppId} was not created after the update", request.Name, app.Id);
            }
        }
    }

    /// <summary>Requests for the declared schedules the app lacks: none with the same "App name: schedule name", none doing the same Action on the same timing.</summary>
    internal static List<SaveActionScheduleRequest> MissingSchedules(Guid appId, string appName, IEnumerable<ApplicationScheduleDeclaration> declared, IReadOnlyList<ActionSchedule> existing)
    {
        var result = new List<SaveActionScheduleRequest>();
        foreach (var item in declared)
        {
            var name = $"{appName.Trim()}: {item.Name}";
            var cron = string.IsNullOrWhiteSpace(item.Cron) ? null : item.Cron.Trim();
            bool Same(string actionKey, string? otherCron, int? seconds) => actionKey == item.Action && otherCron == cron && (cron is not null || seconds == item.IntervalSeconds);
            if (existing.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) || Same(x.ActionKey, x.CronExpression, x.IntervalSeconds))
                || result.Any(x => x.Name == name)) continue;
            result.Add(new SaveActionScheduleRequest
            {
                ApplicationId = appId,
                ActionKey = item.Action,
                Name = name,
                Description = item.Description,
                ScheduleType = cron is not null ? "Cron" : "Interval",
                CronExpression = cron,
                IntervalSeconds = cron is null ? item.IntervalSeconds : null,
                TimeZone = string.IsNullOrWhiteSpace(item.TimeZone) ? "Etc/UTC" : item.TimeZone,
                Input = item.Input is { ValueKind: System.Text.Json.JsonValueKind.Object } input ? input : System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone()
            });
        }
        return result;
    }

    private async Task<(WebApp App, Guid OwnerId, GitAppSource? Source)> FindAsync(Guid appId, CancellationToken cancellationToken)
    {
        var userId = userContextService.GetUserId();
        if (!await authorizationService.CanAccessAppAsync(appId, userId, cancellationToken))
            throw new KeyNotFoundException("App not found.");
        var info = await appsService.GetAccessibleAppInfoByIdAsync(appId, userId, cancellationToken) ?? throw new KeyNotFoundException("App not found.");
        var ownerId = info.OwnerId ?? userId;
        var app = await dbContext.WebApps.AsNoTracking().FirstAsync(x => x.Id == appId, cancellationToken);
        if (await authorizationService.CanUpdateAppAsync(appId, userId, cancellationToken) && await backfill.TryLinkAsync(appId, ownerId, cancellationToken))
            app = await dbContext.WebApps.AsNoTracking().FirstAsync(x => x.Id == appId, cancellationToken);
        var valid = app.InstalledFromRepo is { Length: > 0 } && app.InstalledFromCommit is { Length: > 0 }
            && AppCatalogInstallService.IsValidSource(app.InstalledFromRepo, (app.InstalledFromFolder ?? "").Trim('/'), app.InstalledFromCommit);
        return (app, ownerId, valid ? new GitAppSource(app.InstalledFromRepo!, (app.InstalledFromFolder ?? "").Trim('/'), app.InstalledFromCommit!, app.InstalledFromBranch) : null);
    }

    /// <summary>The read token saved as the app's own secret at install, or null for an app without one.</summary>
    internal async Task<string?> StoredTokenAsync(Guid appId, CancellationToken cancellationToken)
    {
        if (secrets is null) return null;
        return await secrets.ReadAppSecretAsync(appId, AppCatalogInstallService.TokenSecretName, cancellationToken);
    }

    /// <summary>The app's saved token, only for someone who may update the app and only for the repository and folder it was installed from; else null.</summary>
    public async Task<string?> TokenForOwnRepositoryAsync(Guid appId, GitAppSource source, CancellationToken cancellationToken)
    {
        if (!await authorizationService.CanUpdateAppAsync(appId, userContextService.GetUserId(), cancellationToken)) return null;
        var own = await dbContext.WebApps.AsNoTracking().Where(app => app.Id == appId).Select(app => new { app.InstalledFromRepo, app.InstalledFromFolder }).FirstOrDefaultAsync(cancellationToken);
        return string.Equals(own?.InstalledFromRepo, source.Repo, StringComparison.OrdinalIgnoreCase) && (own?.InstalledFromFolder ?? "").Trim('/') == source.Folder ? await StoredTokenAsync(appId, cancellationToken) : null;
    }

    /// <summary>Null when the app is in no catalog and follows no branch: nobody was asked, so nothing failed either.</summary>
    private static bool? WasChecked(bool isPinned, string? latest, GitAppSource source, bool unread) =>
        isPinned ? !unread : latest is not null ? true : unread || source.Branch is not null && !AppCatalogInstallService.IsExactCommit(source.Branch) ? false : null;

    private static AppCatalogUpdateModel NothingNewer(string commit, string? failure) =>
        failure is null ? None(commit) : new AppCatalogUpdateModel(true, commit, commit, null, false, [], [], [], true, failure);

    private static AppCatalogUpdateModel None(string? commit) => new(false, commit, null, null, false, [], [], []);

    internal static IReadOnlyList<string> Added(IEnumerable<string> before, IEnumerable<string> after) =>
        after.Except(before, StringComparer.Ordinal).ToList();

    /// <summary>True when the files on the server differ from the installed commit (changed, added or removed).</summary>
    internal static bool IsEdited(System.IO.Compression.ZipArchive installed, GitAppSource source, string directory) =>
        !Directory.Exists(directory) || EditedFiles(installed, source, directory, firstOnly: true).Count > 0;

    private const int MaxDiffBytes = 200_000;

    /// <summary>The files on the server that differ from the installed commit, with a line diff of each text file.</summary>
    internal static List<CatalogEditedFile> EditedFiles(System.IO.Compression.ZipArchive installed, GitAppSource source, string directory, bool firstOnly = false)
    {
        var result = new List<CatalogEditedFile>();
        if (!Directory.Exists(directory)) return result;
        var root = Path.GetFullPath(directory);
        var onDisk = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.StartsWith(".git/", StringComparison.Ordinal) && !path.StartsWith("node_modules/", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        var files = AppCatalogInstallService.AppFiles(installed, source).ToList();
        var notStored = AppCatalogInstallService.NotStored(files);
        foreach (var (entry, relative) in files)
        {
            if (!onDisk.Remove(relative))
            {
                // Files left out of the stored source (AGENTS.md, the app's .automatonignore entries) are not kept on the server.
                if (notStored(relative)) continue;
                result.Add(Describe(relative, "removed", ReadEntry(entry), null));
                if (firstOnly) return result;
                continue;
            }
            var original = ReadEntry(entry);
            var current = File.ReadAllBytes(Path.Combine(root, relative));
            if (original.AsSpan().SequenceEqual(current)) continue;
            if (relative == ManifestFile && SameManifest(original, current)) continue;
            if (relative == IgnoreFile) continue;
            result.Add(Describe(relative, "changed", original, current));
            if (firstOnly) return result;
        }
        onDisk.Remove(IgnoreFile);
        foreach (var added in onDisk.OrderBy(x => x, StringComparer.Ordinal))
        {
            result.Add(Describe(added, "added", null, File.ReadAllBytes(Path.Combine(root, added))));
            if (firstOnly) break;
        }
        return result;
    }

    internal static AppCatalogUpdateModel WithoutDiffs(AppCatalogUpdateModel model) =>
        model with { EditedFiles = model.EditedFiles?.Select(file => file with { Diff = null }).ToList() };

    private static byte[] ReadEntry(System.IO.Compression.ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static CatalogEditedFile Describe(string path, string status, byte[]? before, byte[]? after)
    {
        var binary = (before ?? []).Contains((byte)0) || (after ?? []).Contains((byte)0);
        if (binary || (before?.Length ?? 0) > MaxDiffBytes || (after?.Length ?? 0) > MaxDiffBytes)
            return new CatalogEditedFile(path, status, binary, null);
        var diff = CatalogEditDiff.Lines(before is null ? "" : System.Text.Encoding.UTF8.GetString(before), after is null ? "" : System.Text.Encoding.UTF8.GetString(after));
        return new CatalogEditedFile(path, status, false, diff);
    }

    private const string ManifestFile = "automaton.json";
    private const string IgnoreFile = ".automatonignore";

    /// <summary>Fields the server and the CLI write into automaton.json themselves (publishing, naming); they are not code edits.</summary>
    internal static readonly string[] ServerWrittenFields = ["appId", "name", "slug", "server"];

    private static System.Text.Json.Nodes.JsonObject? ParseManifest(byte[] bytes)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(bytes) as System.Text.Json.Nodes.JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>True when two manifests differ only in the fields the server writes.</summary>
    internal static bool SameManifest(byte[] original, byte[] current)
    {
        var a = ParseManifest(original);
        var b = ParseManifest(current);
        if (a is null || b is null) return false;
        foreach (var field in ServerWrittenFields) { a.Remove(field); b.Remove(field); }
        DropDefaults(a);
        DropDefaults(b);
        return System.Text.Json.Nodes.JsonNode.DeepEquals(a, b);
    }

    /// <summary>Removes false, null and empty-object values: the server writes these defaults when it re-serialises the manifest, so a missing one equals a default one.</summary>
    private static void DropDefaults(System.Text.Json.Nodes.JsonObject node)
    {
        foreach (var (key, value) in node.ToList())
        {
            if (value is System.Text.Json.Nodes.JsonObject child) DropDefaults(child);
            if (value is null
                || value is System.Text.Json.Nodes.JsonObject { Count: 0 }
                || value is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var flag) && !flag)
                node.Remove(key);
        }
    }

    /// <summary>Carries the name, slug and other publish fields of the installed manifest, and .automatonignore, into the freshly extracted files.</summary>
    internal static void KeepServerWrittenFiles(string installedDirectory, string stagingDirectory, bool keepIgnoreFile = true)
    {
        var oldIgnore = Path.Combine(installedDirectory, IgnoreFile);
        var newIgnore = Path.Combine(stagingDirectory, IgnoreFile);
        if (keepIgnoreFile && File.Exists(oldIgnore) && !File.Exists(newIgnore)) File.Copy(oldIgnore, newIgnore);

        var oldPath = Path.Combine(installedDirectory, ManifestFile);
        var newPath = Path.Combine(stagingDirectory, ManifestFile);
        if (!File.Exists(oldPath) || !File.Exists(newPath)) return;
        var old = ParseManifest(File.ReadAllBytes(oldPath));
        var next = ParseManifest(File.ReadAllBytes(newPath));
        if (old is null || next is null) return;
        var changed = false;
        foreach (var field in ServerWrittenFields)
        {
            if (!old.TryGetPropertyValue(field, out var value) || value is null) continue;
            next[field] = value.DeepClone();
            changed = true;
        }
        if (changed)
            File.WriteAllText(newPath, next.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
