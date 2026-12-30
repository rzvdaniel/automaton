using Automaton.Api.Data;
using Automaton.Api.Enums;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed class AppDeploymentTargetStateService(ApplicationDbContext dataContext)
{
    private const int MaxRuntimeReports = 200;

    /// <summary>
    /// A Runner could not start a runtime it hosts, or got one back: a running target of this Runner becomes Failed (Studio
    /// shows it down with Retry), and a Failed one running again becomes Running. Other states, such as a deployment in
    /// progress, and targets of other Runners are left alone.
    /// </summary>
    public async Task ApplyRuntimeReportsAsync(
        Guid runnerId, IReadOnlyList<RuntimeStateReport>? reports, CancellationToken cancellationToken = default)
    {
        if (reports is not { Count: > 0 }) return;
        var byTarget = reports.Take(MaxRuntimeReports).GroupBy(item => item.DeploymentTargetId).ToDictionary(group => group.Key, group => group.Last());
        var targets = await dataContext.AppDeploymentTargets
            .Where(target => byTarget.Keys.Contains(target.Id) && target.ExecutionRunnerId == runnerId)
            .ToListAsync(cancellationToken);
        // The host health report owns "crash-looping": a Runner's own state report must not recover a target it lists.
        var crashLooping = reports.Any(item => !item.Failed)
            ? await Automaton.Api.ServerHealth.HostHealthReportService.CrashLoopingTargetsAsync(dataContext, cancellationToken)
            : [];
        foreach (var target in targets)
        {
            var report = byTarget[target.Id];
            if (report.AppId != target.WebAppId) continue;
            RuntimeNotices.Set(target.Id, report.Notice, DateTimeOffset.UtcNow);
            if (!report.Failed && crashLooping.Contains(target.Id)) continue;
            if (report.Failed && target.Status == DeploymentTargetStatus.Running)
            {
                target.Status = DeploymentTargetStatus.Failed;
                target.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else if (!report.Failed && target.Status == DeploymentTargetStatus.Failed && target.ActiveDeploymentOperationId is null)
            {
                target.Status = DeploymentTargetStatus.Running;
                target.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        await dataContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<DeploymentTargetStatus> ClaimMutationAsync(
        Guid appId,
        Guid deploymentTargetId,
        string conflictMessage,
        CancellationToken cancellationToken = default,
        bool recoverInterruptedDeletion = false)
    {
        var originalStatus = await dataContext.AppDeploymentTargets
            .AsNoTracking()
            .Where(target => target.Id == deploymentTargetId && target.WebAppId == appId)
            .Select(target => (DeploymentTargetStatus?)target.Status)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                $"Deployment target '{deploymentTargetId}' does not belong to app '{appId}'.");
        if (originalStatus == DeploymentTargetStatus.Deploying)
        {
            if (recoverInterruptedDeletion && await dataContext.AppDeploymentTargets.AsNoTracking()
                .AnyAsync(t => t.Id == deploymentTargetId && t.WebAppId == appId
                    && t.ActiveDeploymentOperationId == null && t.ActiveDeploymentExecutionAttemptId == null, cancellationToken))
                return DeploymentTargetStatus.Failed;
            throw new AppDeploymentTargetConflictException(conflictMessage);
        }

        if (dataContext.Database.IsRelational())
        {
            var now = DateTimeOffset.UtcNow;
            var updated = await dataContext.AppDeploymentTargets
                .Where(target =>
                    target.Id == deploymentTargetId &&
                    target.WebAppId == appId &&
                    target.Status == originalStatus)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(target => target.Status, DeploymentTargetStatus.Deploying)
                    .SetProperty(target => target.ActiveDeploymentOperationId, (Guid?)null)
                    .SetProperty(target => target.ActiveDeploymentExecutionAttemptId, (Guid?)null)
                    .SetProperty(target => target.UpdatedAt, now), cancellationToken);
            if (updated != 1)
            {
                throw new AppDeploymentTargetConflictException(conflictMessage);
            }
            return originalStatus;
        }

        var target = await GetTargetAsync(appId, deploymentTargetId, cancellationToken);
        if (target.Status != originalStatus)
        {
            throw new AppDeploymentTargetConflictException(conflictMessage);
        }
        target.Status = DeploymentTargetStatus.Deploying;
        target.ActiveDeploymentOperationId = null;
        target.ActiveDeploymentExecutionAttemptId = null;
        target.UpdatedAt = DateTimeOffset.UtcNow;
        await dataContext.SaveChangesAsync(cancellationToken);
        return originalStatus;
    }

    public async Task ReleaseMutationAsync(
        Guid appId,
        Guid deploymentTargetId,
        DeploymentTargetStatus status,
        CancellationToken cancellationToken = default,
        Guid? deletionClaimId = null)
    {
        if (dataContext.Database.IsRelational())
        {
            var now = DateTimeOffset.UtcNow;
            var targets = dataContext.AppDeploymentTargets
                .Where(target =>
                    target.Id == deploymentTargetId &&
                    target.WebAppId == appId &&
                    target.Status == DeploymentTargetStatus.Deploying);
            if (deletionClaimId.HasValue)
            {
                targets = targets.Where(target => dataContext.WebApps.Any(app =>
                    app.Id == appId && app.DeletionClaimId == deletionClaimId));
            }
            await targets
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(target => target.Status, status)
                    .SetProperty(target => target.ActiveDeploymentOperationId, (Guid?)null)
                    .SetProperty(target => target.ActiveDeploymentExecutionAttemptId, (Guid?)null)
                    .SetProperty(target => target.UpdatedAt, now), cancellationToken);
            return;
        }

        var target = await GetTargetAsync(appId, deploymentTargetId, cancellationToken);
        var ownsDeletionClaim = !deletionClaimId.HasValue || await dataContext.WebApps
            .AsNoTracking()
            .AnyAsync(app => app.Id == appId && app.DeletionClaimId == deletionClaimId, cancellationToken);
        if (ownsDeletionClaim && target.Status == DeploymentTargetStatus.Deploying)
        {
            target.Status = status;
            target.ActiveDeploymentOperationId = null;
            target.ActiveDeploymentExecutionAttemptId = null;
            target.UpdatedAt = DateTimeOffset.UtcNow;
            await dataContext.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task MarkStartedAsync(
        Guid appId, Guid deploymentTargetId, CancellationToken cancellationToken = default,
        Guid? deploymentOperationId = null, Guid? executionAttemptId = null)
    {
        await using var transaction = await new AppDeletionClaimService(dataContext)
            .OpenAdmissionAsync(appId, cancellationToken);
        await MarkStartedCoreAsync(appId, deploymentTargetId, cancellationToken, deploymentOperationId, executionAttemptId);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    private async Task MarkStartedCoreAsync(
        Guid appId,
        Guid deploymentTargetId,
        CancellationToken cancellationToken = default,
        Guid? deploymentOperationId = null,
        Guid? executionAttemptId = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (dataContext.Database.IsRelational())
        {
            var updated = await dataContext.AppDeploymentTargets
                .Where(target =>
                    target.Id == deploymentTargetId &&
                    target.WebAppId == appId &&
                    (target.Status != DeploymentTargetStatus.Deploying ||
                     (deploymentOperationId.HasValue &&
                      target.ActiveDeploymentOperationId == deploymentOperationId)))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(target => target.Status, DeploymentTargetStatus.Deploying)
                    .SetProperty(target => target.LastDeploymentAt, now)
                    .SetProperty(target => target.ActiveDeploymentOperationId, deploymentOperationId)
                    .SetProperty(target => target.ActiveDeploymentExecutionAttemptId, executionAttemptId)
                    .SetProperty(target => target.UpdatedAt, now), cancellationToken);
            if (updated == 1)
            {
                return;
            }

            if (await dataContext.AppDeploymentTargets.AnyAsync(
                    target => target.Id == deploymentTargetId && target.WebAppId == appId,
                    cancellationToken))
            {
                throw new AppDeploymentTargetConflictException(
                    "A deployment is already active for this target.");
            }

            throw new InvalidOperationException(
                $"Deployment target '{deploymentTargetId}' does not belong to app '{appId}'.");
        }

        var target = await GetTargetAsync(appId, deploymentTargetId, cancellationToken);
        if (target.Status == DeploymentTargetStatus.Deploying &&
            (!deploymentOperationId.HasValue || target.ActiveDeploymentOperationId != deploymentOperationId))
        {
            throw new AppDeploymentTargetConflictException(
                "A deployment is already active for this target.");
        }
        target.Status = DeploymentTargetStatus.Deploying;
        target.LastDeploymentAt = now;
        target.ActiveDeploymentOperationId = deploymentOperationId;
        target.ActiveDeploymentExecutionAttemptId = executionAttemptId;
        target.UpdatedAt = now;
        await dataContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>After a failed save, so the next one does not repeat it.</summary>
    public void ForgetUnsavedChanges() => dataContext.ChangeTracker.Clear();

    public async Task MarkCompletedAsync(
        Guid appId,
        Guid deploymentTargetId,
        bool success,
        CancellationToken cancellationToken = default,
        bool? genericRuntimeDeployed = null,
        Guid? deploymentOperationId = null,
        Guid? executionAttemptId = null)
    {
        var target = await GetTargetAsync(appId, deploymentTargetId, cancellationToken);
        if (target.Status != DeploymentTargetStatus.Deploying)
        {
            throw new AppDeploymentTargetConflictException(
                "This deployment is no longer the active operation for the target.");
        }
        if (deploymentOperationId.HasValue && target.ActiveDeploymentOperationId != deploymentOperationId)
        {
            throw new AppDeploymentTargetConflictException(
                "This deployment is no longer the active operation for the target.");
        }
        if (executionAttemptId.HasValue && target.ActiveDeploymentExecutionAttemptId != executionAttemptId)
        {
            throw new AppDeploymentTargetConflictException(
                "This deployment is no longer the active execution attempt for the target.");
        }
        var now = DateTimeOffset.UtcNow;
        target.Status = success ? DeploymentTargetStatus.Running : DeploymentTargetStatus.Failed;
        target.ActiveDeploymentOperationId = null;
        target.ActiveDeploymentExecutionAttemptId = null;
        target.UpdatedAt = now;
        if (success)
        {
            if (genericRuntimeDeployed.HasValue)
                target.GenericRuntimeDeployed = genericRuntimeDeployed.Value;
            target.LastSuccessfulDeploymentAt = now;
            if (target.IsDefault)
            {
                var app = await dataContext.WebApps.FirstOrDefaultAsync(x => x.Id == appId, cancellationToken);
                if (app is not null) app.DeployedFromCommit = app.InstalledFromCommit;
            }
        }
        await dataContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<Entities.AppDeploymentTarget> GetTargetAsync(
        Guid appId,
        Guid deploymentTargetId,
        CancellationToken cancellationToken)
    {
        return await dataContext.AppDeploymentTargets.SingleOrDefaultAsync(
                target => target.Id == deploymentTargetId && target.WebAppId == appId,
                cancellationToken)
            ?? throw new InvalidOperationException(
                $"Deployment target '{deploymentTargetId}' does not belong to app '{appId}'.");
    }
}
