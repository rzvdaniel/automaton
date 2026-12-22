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

        var current = ApplicationContractSerialization.Deserialize(app.ApplicationContractJson);
        var (target, token) = await RepositoryAsync(request, cancellationToken);
        if (await catalog.PinnedAsync(target.Repo, target.Folder, cancellationToken) is not null)
            throw new InvalidOperationException("A catalog on this server lists that app, so install it from the catalog. Nothing was changed.");
        if (current.Secrets.Any(secret => secret.Name == AppCatalogInstallService.TokenSecretName) || await StoredTokenAsync(appId, cancellationToken) is not null)
            throw new InvalidOperationException($"This app already uses its own secret {AppCatalogInstallService.TokenSecretName}, and a connected app keeps its repository token under that name. Remove or rename it first. Nothing was changed.");

        using var package = await installer.DownloadAsync(target, cancellationToken, token);
        var next = AppCatalogInstallService.ReadManifest(package, target).Application;
        RequireSameStorage(current, next);
        await CheckDeployAsync(appId, ownerId, target, package, cancellationToken);
        if (!request.ConfirmReplace)
            throw new InvalidOperationException($"Connecting replaces the files of '{app.Name}' with {target.Repo} at {target.Commit[..7]} and deploys them. The current files are saved as a version; the address, data, settings and secrets stay. Confirm to go on. Nothing was changed.");

        await LinkAsync(app.Id, userId, target, token, cancellationToken);
        try
        {
            if (Directory.Exists(fileStorageService.GetAppSourceDirectoryPath(ownerId, appId)))
                await versions.CreateSnapshotAsync(appId, userId, AppVersionTrigger.ManualSave, summary: $"Your files before connecting to {target.Repo}");
            // The uploaded app's ignore list could leave out files the repository needs to build.
            await ReplaceFilesAsync(appId, ownerId, target, package, cancellationToken, keepIgnoreFile: false);
        }
        catch
        {
            await UnlinkAsync(appId, userId, token is not null);
            throw;
        }
        await auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            Action = AuditActions.InstalledFromSource,
            EntityType = AuditEntityTypes.App,
            EntityId = appId,
            EventType = AuditEventTypes.AppInstalledFromSource,
            Message = $"App '{app.Name}' was connected to {target.Repo} at {target.Commit[..7]}",
            Outcome = AuditOutcomes.Success,
            ActorUserId = userId,
            Metadata = new { target.Repo, target.Folder, target.Commit, Branch = target.Branch ?? "HEAD" }
        });
        return await deployment.AcceptAsync(appId, userId, ownerId, null, false, cancellationToken);
    }

    /// <summary>The token is used, and later saved with the app, only when GitHub does not find the repository without it, never after a rate limit or an outage: others who deploy the app could read it there.</summary>
    private async Task<(GitAppSource Source, string? Token)> RepositoryAsync(AppGitConnectRequest request, CancellationToken cancellationToken)
    {
        var source = new CatalogInstallRequest { Repo = request.Repo, Folder = request.Folder, Branch = string.IsNullOrWhiteSpace(request.Branch) ? "HEAD" : request.Branch };
        try { return await installer.SourceAndTokenAsync(source, cancellationToken); }
        catch (GitRepositoryNotFoundException) when (!string.IsNullOrWhiteSpace(request.TokenSecret))
        {
            source.TokenSecret = request.TokenSecret;
            return await installer.SourceAndTokenAsync(source, cancellationToken);
        }
    }

    /// <summary>A repository the server would refuse to deploy is refused here, before anything of the app changes.</summary>
    private async Task CheckDeployAsync(Guid appId, Guid ownerId, GitAppSource target, System.IO.Compression.ZipArchive package, CancellationToken cancellationToken)
    {
        var directory = $"{Path.GetFullPath(fileStorageService.GetAppSourceDirectoryPath(ownerId, appId)).TrimEnd(Path.DirectorySeparatorChar)}.check-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(directory);
            await AppCatalogInstallService.ExtractAsync(package, target, directory, cancellationToken);
            await StoredSourceDeploymentService.CheckAsync(appId, directory, cancellationToken);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    /// <summary>The link is saved before the token: a linked app never receives the token, and saving a secret can restart the app.</summary>
    private async Task LinkAsync(Guid appId, Guid userId, GitAppSource target, string? token, CancellationToken cancellationToken)
    {
        await SaveLinkAsync(appId, target, cancellationToken);
        if (token is null) return;
        try { await secrets!.SetAsync(appId, userId, AppCatalogInstallService.TokenSecretName, token, cancellationToken); }
        catch
        {
            await UnlinkAsync(appId, userId, removeToken: true);
            throw;
        }
    }

    private async Task UnlinkAsync(Guid appId, Guid userId, bool removeToken)
    {
        // The token goes first, so an app without a link never has it.
        if (removeToken) await secrets!.DeleteAsync(appId, userId, AppSecretScopes.App, AppCatalogInstallService.TokenSecretName, CancellationToken.None);
        await SaveLinkAsync(appId, null, CancellationToken.None);
    }

    private async Task SaveLinkAsync(Guid appId, GitAppSource? source, CancellationToken cancellationToken)
    {
        var entity = await dbContext.WebApps.FirstAsync(x => x.Id == appId, cancellationToken);
        entity.InstalledFromRepo = source?.Repo;
        entity.InstalledFromFolder = source?.Folder;
        entity.InstalledFromCommit = source?.Commit;
        entity.InstalledFromBranch = source is null ? null : source.Branch ?? "HEAD";
        entity.CatalogUpdatesPaused = false;
        entity.Updated = DateTime.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>An app whose data folder, mounts or volumes differ would start without the data it has now.</summary>
    internal static void RequireSameStorage(ApplicationContract current, ApplicationContract next)
    {
        static string Folder(string? path) => (path ?? "").Trim().Trim('/');
        static IEnumerable<string> Places(ApplicationContract contract) =>
            contract.Storage.Mounts.Select(mount => $"mount {mount.Name} at {Folder(mount.RelativePath)}")
                .Concat((contract.Compose?.Volumes ?? []).Select(volume => $"volume {volume}"))
                .Concat((contract.Compose?.Services ?? []).SelectMany(service => service.Mounts).Select(mount => $"volume {mount.Name} at {mount.Target}"))
                .Append(contract.Compose is null ? $"data folder {Folder(contract.Storage.DataDirectory)}" : "Compose services");
        var lost = Places(current).Except(Places(next), StringComparer.Ordinal).ToList();
        if (lost.Count > 0)
            throw new InvalidOperationException($"The repository's automaton.json does not keep this app's data where it is now ({string.Join(", ", lost)}), so the app would start without it. Declare the same storage there, then try again. Nothing was changed.");
    }
}
