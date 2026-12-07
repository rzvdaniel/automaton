using Automaton.Api.Constants;
using Automaton.Api.Models;
using Automaton.Api.Services.Interfaces;
using Automaton.Identity.TwoFactor;

namespace Automaton.Api.Services;

public sealed class TwoFactorAuditAdapter(IAuditEventService audit) : ITwoFactorAudit
{
    public Task RecordAsync(string action, Guid userId, Guid? actorId, CancellationToken cancellationToken)
    {
        var mapped = Map(action);
        if (mapped is null)
            return Task.CompletedTask;

        var failed = mapped.Value.EventType is AuditEventTypes.TwoFactorFailed;
        return audit.WriteAsync(new AuditEventWriteRequest
        {
            Action = mapped.Value.Action,
            EntityType = AuditEntityTypes.User,
            EntityId = userId,
            EventType = mapped.Value.EventType,
            Message = mapped.Value.Message,
            Outcome = failed ? AuditOutcomes.Failed : AuditOutcomes.Success,
            ActorUserId = actorId ?? (failed ? null : userId),
            TargetUserId = userId
        }, cancellationToken);
    }

    private static (string EventType, string Action, string Message)? Map(string action) => action switch
    {
        "two-factor.enabled" => (AuditEventTypes.TwoFactorEnabled, AuditActions.Enabled, "Two-factor sign-in enabled."),
        "two-factor.disabled" => (AuditEventTypes.TwoFactorDisabled, AuditActions.Disabled, "Two-factor sign-in disabled."),
        "two-factor.reset" => (AuditEventTypes.TwoFactorReset, AuditActions.Changed, "Two-factor sign-in reset."),
        "two-factor.recovery-code-used" => (AuditEventTypes.RecoveryCodeUsed, AuditActions.Succeeded, "A recovery code was used to sign in."),
        "two-factor.failed" or "two-factor.secret-undecryptable" => (AuditEventTypes.TwoFactorFailed, AuditActions.Failed, "A second-step code was not accepted."),
        _ => null
    };
}
