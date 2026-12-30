using System.Diagnostics;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services.Interfaces;
using Automaton.Api.Constants;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

/// <summary>
/// Applies API-side package state after the Runner reports a successful deployment.
/// </summary>
public sealed class DeploymentPackageFinalizationService(
    ApplicationDbContext dataContext,
    AppFileStorageService fileStorageService,
    BackendRouteConfigService backendRouteConfigService,
    MachineStaticAppPublicationService? staticPublication = null,
    TimeSpan? routeLoadTime = null)
{
    // Traefik loads a changed route file at most every 2 seconds; until then a new app answers 404 (#2821).
    private static readonly TimeSpan DefaultRouteLoadTime = TimeSpan.FromSeconds(3);

    public async Task FinalizeAsync(
        Guid appId,
        Guid deploymentTargetId,
        Guid ownerId,
        Runner runner,
        IFormFile file,
        ApplicationContract packageApplication,
        CancellationToken cancellationToken,
        Guid? deploymentOperationId = null)
    {
        // Source and managed artifacts belong to the project owner for project apps, where Studio deploy
        // reads them even when a project editor ran the deploy (forking still reads the first linked user).
        var sourceOwnerId = await ResolveSourceOwnerIdAsync(appId, ownerId, cancellationToken);
        await DeployPackageContractService.PersistAsync(dataContext, appId, packageApplication, cancellationToken);
        await PersistSourceAsync(appId, sourceOwnerId, file, cancellationToken);
        await fileStorageService.UpdateAppStorageMetadataAsync(sourceOwnerId, appId, metadata =>
        {
            metadata.DevelopmentMode = AppDevelopmentModes.Local;
            metadata.SourceModifiedAtUtc = DateTime.UtcNow;
        });
        var hasRoute = packageApplication.Runtime.Command is not null
            || packageApplication.Compose is not null || packageApplication.IsStaticSite;
        var isNewRoute = hasRoute && !await dataContext.AppDeploymentTargets
            .AnyAsync(target => target.Id == deploymentTargetId && target.GenericRuntimeDeployed, cancellationToken);
        await backendRouteConfigService.RefreshAsync(cancellationToken, deploymentTargetId, hasRoute);
        var written = Stopwatch.StartNew();
        await RepublishStaticSiteAsync(appId, deploymentTargetId, ownerId, packageApplication, cancellationToken);
        var remaining = (routeLoadTime ?? DefaultRouteLoadTime) - written.Elapsed;
        if (isNewRoute && remaining > TimeSpan.Zero) await Task.Delay(remaining, cancellationToken);
    }

    // Moving the Live environment to another Runner removes the published copy from the old Runner.
    // Republishing after each Live deploy keeps a public static site served from its current Runner.
    private async Task RepublishStaticSiteAsync(
        Guid appId,
        Guid deploymentTargetId,
        Guid ownerId,
        ApplicationContract packageApplication,
        CancellationToken cancellationToken)
    {
        if (staticPublication is null || !packageApplication.IsStaticSite) return;
        var isLive = await dataContext.AppDeploymentTargets
            .AnyAsync(target => target.Id == deploymentTargetId && target.IsDefault, cancellationToken);
        if (!isLive) return;
        var app = await dataContext.WebApps.SingleAsync(app => app.Id == appId, cancellationToken);
        await staticPublication.PublishIfAssignedAsync(app, ownerId, cancellationToken);
    }

    /// <summary>
    /// Stores the package's secret declarations before the Runner starts the new runtime, which loads
    /// secrets while the rest of the contract is persisted only after the deployment succeeds.
    /// </summary>
    public async Task PersistSecretDeclarationsAsync(Guid appId, ApplicationContract packageApplication, CancellationToken cancellationToken)
    {
        var app = await dataContext.WebApps.SingleOrDefaultAsync(item => item.Id == appId, cancellationToken);
        if (app is null) return;
        ApplicationContract stored;
        try { stored = ApplicationContractSerialization.Deserialize(app.ApplicationContractJson); }
        // A stored contract that no longer reads stays untouched; the deployment finalizes a new one.
        catch (InvalidOperationException) { return; }
        catch (System.Text.Json.JsonException) { return; }
        await AppConnectionDeclarations.ApplyAsync(dataContext, app, packageApplication, cancellationToken);
        if (DeclaresTheSame(stored, packageApplication))
        {
            await dataContext.SaveChangesAsync(cancellationToken);
            return;
        }
        var permissions = packageApplication.Permissions ?? [];
        stored.Secrets = packageApplication.Secrets ?? [];
        stored.Permissions = permissions;
        stored.Settings = packageApplication.Settings ?? [];
        stored.Schedules = packageApplication.Schedules ?? [];
        stored.Offers = packageApplication.Offers ?? [];
        stored.Connections = packageApplication.Connections ?? [];
        var removedApprovals = await dataContext.AppPermissionApprovals
            .Where(approval => approval.AppId == appId && !permissions.Contains(approval.Permission))
            .ToListAsync(cancellationToken);
        foreach (var approval in removedApprovals)
        {
            if (approval.ProtectedKey is not null || approval.Status == AppPermissionStatuses.Approved)
                approval.Status = AppPermissionStatuses.Revoked;
            approval.ProtectedKey = null;
            approval.TokenHash = null;
            approval.UpdatedAtUtc = DateTime.UtcNow;
        }
        StoreIfValid(app, stored);
        await dataContext.SaveChangesAsync(cancellationToken);
    }

    // Together with the runtime that is replaced, such as a static site, the new declarations can be invalid.
    private static void StoreIfValid(WebApp app, ApplicationContract stored)
    {
        if (ApplicationContractValidator.Validate(stored).Count > 0) stored.Connections = [];
        if (ApplicationContractValidator.Validate(stored).Count == 0)
            app.ApplicationContractJson = ApplicationContractSerialization.Serialize(stored);
    }

    private static bool DeclaresTheSame(ApplicationContract stored, ApplicationContract package)
    {
        static string Text(ApplicationContract contract) => System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            contract.Secrets ?? [], contract.Permissions ?? [], contract.Settings ?? [], contract.Schedules ?? [],
            contract.Offers ?? [], contract.Connections ?? []
        });
        return Text(stored) == Text(package);
    }

    public Task RestoreRoutesAsync(Guid deploymentTargetId)
    {
        ForgetPendingRoute(deploymentTargetId);
        return backendRouteConfigService.RefreshAsync(CancellationToken.None);
    }

    public void ForgetPendingRoute(Guid deploymentTargetId) => backendRouteConfigService.ForgetPending(deploymentTargetId);

    internal async Task<Guid> ResolveSourceOwnerIdAsync(Guid appId, Guid actingUserId, CancellationToken cancellationToken)
    {
        var projectOwnerId = await dataContext.WebApps
            .Where(app => app.Id == appId && app.ProjectId != null)
            .Join(dataContext.Projects, app => app.ProjectId, project => project.Id, (app, project) => (Guid?)project.OwnerId)
            .FirstOrDefaultAsync(cancellationToken);
        return projectOwnerId ?? actingUserId;
    }

    private async Task PersistSourceAsync(
        Guid appId,
        Guid ownerId,
        IFormFile file,
        CancellationToken cancellationToken)
    {
        var sourceRoot = fileStorageService.GetAppSourceDirectoryPath(ownerId, appId);
        await using var stream = file.OpenReadStream();
        await AppSourceArchiveInstaller.InstallAsync(stream, sourceRoot, cancellationToken);
    }
}
