using Automaton.Api.Constants;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed partial class AppCatalogUpdateService
{
    /// <summary>Makes an uploaded app follow a Git repository: its files are saved as a version, replaced by the repository's newest commit and deployed. The app, its data, settings and secrets stay.</summary>
    public async Task<DeploymentOperationResponse> ConnectAsync(Guid appId, AppGitConnectRequest request, CancellationToken cancellationToken)
    {
        var userId = userContextService.GetUserId();
        var (app, ownerId, source) = await FindAsync(appId, cancellationToken);
        if (!await authorizationService.CanUpdateAppAsync(appId, userId, cancellationToken))
            throw new UnauthorizedAccessException("You do not have permission to update this app.");
        if (source is not null) throw new InvalidOperationException($"This app already gets its updates from {source.Repo}. Nothing was changed.");

        var (target, token) = await installer.SourceAndTokenAsync(
            new CatalogInstallRequest { Repo = request.Repo, Folder = request.Folder, Branch = string.IsNullOrWhiteSpace(request.Branch) ? "HEAD" : request.Branch, TokenSecret = request.TokenSecret }, cancellationToken);
        if (await catalog.PinnedAsync(target.Repo, target.Folder, cancellationToken) is not null)
            throw new InvalidOperationException("A catalog on this server lists that app, so install it from the catalog. Nothing was changed.");
        if (token is not null && await StoredTokenAsync(appId, cancellationToken) is not null)
            throw new InvalidOperationException($"This app already has its own secret {AppCatalogInstallService.TokenSecretName}, which would be overwritten. Remove or rename it first. Nothing was changed.");

        using var package = await installer.DownloadAsync(target, cancellationToken, token);
        var next = AppCatalogInstallService.ReadManifest(package, target).Application;
        StoredSourceDeploymentService.RequireStorable(next);
        RequireSameStorage(ApplicationContractSerialization.Deserialize(app.ApplicationContractJson), next);
        if (!request.ConfirmReplace)
            throw new InvalidOperationException($"Connecting replaces the files of '{app.Name}' with {target.Repo} at {target.Commit[..7]} and deploys them. The current files are saved as a version; the address, data, settings and secrets stay. Confirm to go on. Nothing was changed.");

        await versions.CreateSnapshotAsync(appId, userId, AppVersionTrigger.ManualSave, summary: $"Your files before connecting to {target.Repo}");
        // The uploaded app's ignore list could leave out files the repository needs to build.
        await ReplaceFilesAsync(appId, ownerId, target, package, cancellationToken, keepIgnoreFile: false);
        var entity = await dbContext.WebApps.FirstAsync(x => x.Id == appId, cancellationToken);
        entity.InstalledFromRepo = target.Repo;
        entity.InstalledFromFolder = target.Folder;
        entity.InstalledFromCommit = target.Commit;
        entity.InstalledFromBranch = target.Branch ?? "HEAD";
        entity.CatalogUpdatesPaused = false;
        entity.Updated = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        if (token is not null) await secrets!.SetAsync(appId, userId, AppCatalogInstallService.TokenSecretName, token, cancellationToken);
        await auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            Action = AuditActions.InstalledFromSource,
            EntityType = AuditEntityTypes.App,
            EntityId = appId,
            EventType = AuditEventTypes.AppInstalledFromSource,
            Message = $"App '{entity.Name}' was connected to {target.Repo} at {target.Commit[..7]}",
            Outcome = AuditOutcomes.Success,
            ActorUserId = userId,
            Metadata = new { target.Repo, target.Folder, target.Commit, Branch = entity.InstalledFromBranch }
        });
        return await deployment.AcceptAsync(appId, userId, ownerId, null, false, cancellationToken);
    }

    /// <summary>An app whose data folder, mounts or volumes differ would start without the data it has now.</summary>
    internal static void RequireSameStorage(ApplicationContract current, ApplicationContract next)
    {
        static string Folder(string? path) => (path ?? "").Trim().Trim('/');
        static IEnumerable<string> Places(ApplicationContract contract) =>
            contract.Storage.Mounts.Select(mount => $"mount {mount.Name} at {Folder(mount.RelativePath)}")
                .Concat((contract.Compose?.Volumes ?? []).Select(volume => $"volume {volume}"))
                .Append(contract.Compose is null ? $"data folder {Folder(contract.Storage.DataDirectory)}" : "Compose services");
        var lost = Places(current).Except(Places(next), StringComparer.Ordinal).ToList();
        if (lost.Count > 0)
            throw new InvalidOperationException($"The repository's automaton.json does not keep this app's data where it is now ({string.Join(", ", lost)}), so the app would start without it. Declare the same storage there, then try again. Nothing was changed.");
    }
}
