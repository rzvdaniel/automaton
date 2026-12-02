using Automaton.Api.Data;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

/// <summary>Lists the saved versions of an app's source and puts one back, redeploying the app the way "Deploy" does.</summary>
public sealed class AppVersionRestoreService(
    ApplicationDbContext dbContext,
    AppVersionService versions,
    AppFileStorageService fileStorageService,
    AppsService appsService,
    ResourceAuthorizationService authorizationService,
    StoredSourceDeploymentService deployment)
{
    /// <exception cref="KeyNotFoundException">The app does not exist for this user.</exception>
    public async Task<List<AppVersionDto>> ListAsync(Guid appId, Guid userId, CancellationToken cancellationToken)
    {
        if (!await authorizationService.CanAccessAppAsync(appId, userId, cancellationToken))
            throw new KeyNotFoundException("App not found.");
        var rows = await dbContext.AppVersions.AsNoTracking()
            .Where(x => x.AppId == appId)
            .OrderByDescending(x => x.VersionNumber)
            .ToListAsync(cancellationToken);
        var ownerId = await OwnerIdAsync(appId, userId, cancellationToken);
        // Old snapshots are pruned from disk, so only the ones still on disk can be restored.
        return rows.Select(x => new AppVersionDto
        {
            Id = x.Id,
            AppId = x.AppId,
            VersionNumber = x.VersionNumber,
            Summary = x.Summary ?? "Snapshot created",
            Trigger = x.Trigger.ToString(),
            Source = AppVersionService.GetEffectiveSource(x),
            Reason = AppVersionService.GetEffectiveReason(x),
            CreatedAt = x.CreatedAt,
            CreatedBy = x.CreatedBy.ToString(),
            AiSessionId = x.AiSessionId,
            AiModel = x.AiModel,
            SnapshotCreated = true,
            Restorable = fileStorageService.GetVersionSnapshotFilesPath(ownerId, appId, x.VersionNumber) is not null
        }).ToList();
    }

    /// <exception cref="KeyNotFoundException">The app or version does not exist for this user.</exception>
    /// <exception cref="UnauthorizedAccessException">The user cannot update the app.</exception>
    /// <exception cref="InvalidOperationException">The version's files are no longer stored.</exception>
    public async Task<DeploymentOperationResponse> RestoreAsync(Guid appId, int versionNumber, Guid userId, CancellationToken cancellationToken)
    {
        var ownerId = await RestoreFilesAsync(appId, versionNumber, userId, cancellationToken);
        return await deployment.AcceptAsync(appId, userId, ownerId, null, false, cancellationToken);
    }

    /// <summary>Puts the saved files in place (after saving the current ones) and returns the app owner's id.</summary>
    internal async Task<Guid> RestoreFilesAsync(Guid appId, int versionNumber, Guid userId, CancellationToken cancellationToken)
    {
        if (!await authorizationService.CanAccessAppAsync(appId, userId, cancellationToken))
            throw new KeyNotFoundException("App not found.");
        if (!await authorizationService.CanUpdateAppAsync(appId, userId, cancellationToken))
            throw new UnauthorizedAccessException("You do not have permission to restore this app.");
        if (!await dbContext.AppVersions.AnyAsync(x => x.AppId == appId && x.VersionNumber == versionNumber, cancellationToken))
            throw new KeyNotFoundException("Version not found.");
        var ownerId = await OwnerIdAsync(appId, userId, cancellationToken);
        var snapshot = fileStorageService.GetVersionSnapshotFilesPath(ownerId, appId, versionNumber)
            ?? throw new InvalidOperationException("The files of this version are no longer stored.");

        var directory = Path.GetFullPath(fileStorageService.GetAppSourceDirectoryPath(ownerId, appId)).TrimEnd(Path.DirectorySeparatorChar);
        var staging = $"{directory}.restore-{Guid.NewGuid():N}";
        // Copy first: saving the current files below can prune the oldest version, which may be this one.
        CopyDirectory(snapshot, staging);
        try
        {
            // Keep what is there now, so the restore can itself be undone.
            await versions.CreateSnapshotAsync(appId, userId, AppVersionTrigger.Restore, summary: $"Before restoring version {versionNumber}");
            SwapIn(directory, staging);
        }
        catch
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            throw;
        }

        return ownerId;
    }

    private async Task<Guid> OwnerIdAsync(Guid appId, Guid userId, CancellationToken cancellationToken) =>
        (await appsService.GetAccessibleAppInfoByIdAsync(appId, userId, cancellationToken))?.OwnerId ?? userId;

    /// <summary>Replaces <paramref name="directory"/> with <paramref name="staging"/>, keeping the server-written manifest fields; the old files come back if the swap fails.</summary>
    internal static void SwapIn(string directory, string staging)
    {
        var previous = $"{directory}.previous-{Guid.NewGuid():N}";
        try
        {
            AppCatalogUpdateService.KeepServerWrittenFiles(directory, staging);
            if (Directory.Exists(directory)) Directory.Move(directory, previous);
            Directory.Move(staging, directory);
        }
        catch
        {
            if (!Directory.Exists(directory) && Directory.Exists(previous)) Directory.Move(previous, directory);
            throw;
        }
        if (Directory.Exists(previous)) Directory.Delete(previous, true);
    }

    internal static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
