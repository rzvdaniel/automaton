using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Data;

namespace Automaton.Api.Services;

/// <summary>
/// Applies ownership and relationship rules when a user deletes a generic Runner.
/// </summary>
public sealed class RunnerDeletionService(
    ApplicationDbContext dbContext,
    RunnerDeletionPolicy deletionPolicy,
    IAuditEventService auditEventService,
    UserContextService userContextService,
    RunnerExecutionRevocationService executions,
    RunnerTunnelRegistry? tunnels = null)
{
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken, bool hostCleanupConfirmed = false,
        bool abandonOffline = false)
    {
        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            : null;
        await deletionPolicy.EnsureCanDeleteAsync(id, cancellationToken, abandonOffline);

        var runner = await dbContext.Runners
            .Include(x => x.RunnerUsers)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (runner == null)
            return;

        if (!abandonOffline && (!runner.DeletionRequestedAtUtc.HasValue || !hostCleanupConfirmed))
            throw new InvalidOperationException("Prepare Runner removal and confirm its host cleanup before deleting the registration.");
        if (RunnerPresenceEvaluator.IsOnline(runner.ConnectionId, runner.LastHeartbeatAtUtc, DateTime.UtcNow))
            throw new InvalidOperationException("The Runner is still online. Run its uninstall command on the server before confirming removal, or wait until it is offline.");

        await executions.RevokeAsync(id, cancellationToken);
        if (runner.ApiKeyId is Guid keyId)
        {
            var key = await dbContext.ApiKeys.SingleOrDefaultAsync(key => key.Id == keyId, cancellationToken);
            if (key is not null) key.IsActive = false;
        }
        dbContext.Runners.Remove(runner);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        tunnels?.CloseGateways(id);

        await RecordDeletedAsync(runner, abandonOffline, cancellationToken);
    }

    private Task RecordDeletedAsync(Runner entity, bool abandonOffline, CancellationToken cancellationToken)
        => auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            Action = AuditActions.Deleted,
            EntityType = AuditEntityTypes.Runner,
            EntityId = entity.Id,
            EventType = AuditEventTypes.RunnerDeleted,
            Message = abandonOffline
                ? $"Runner '{entity.Name}' was deleted while offline; host cleanup was skipped"
                : $"Runner '{entity.Name}' was deleted after owner-confirmed host cleanup",
            Outcome = AuditOutcomes.Success,
            ActorUserId = userContextService.GetUserId(),
            Metadata = new { entity.Name, entity.Version, entity.MachineName, entity.IpAddress, AbandonedOffline = abandonOffline }
        }, cancellationToken);
}
