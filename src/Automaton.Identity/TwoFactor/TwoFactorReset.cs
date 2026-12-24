using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Identity.TwoFactor;

public sealed class TwoFactorReset(
    ApplicationDbContext db,
    ISessionIssuer sessions,
    ITwoFactorAudit audit,
    ITwoFactorSecretProtector protector,
    TimeProvider clock,
    TwoFactorOptions options)
{
    private readonly CodeChecker checker = new(db, protector, clock, options);

    public async Task<bool> ResetAsync(Guid targetUserId, Guid? actingAdministratorId, string? administratorCode, CancellationToken cancellationToken)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            if (actingAdministratorId is { } admin && !await AdministratorAcceptedAsync(admin, targetUserId, administratorCode, cancellationToken))
                return false;
            await ClearAsync(db, targetUserId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await sessions.RevokeRefreshTokensAsync(targetUserId, null, cancellationToken);
        await audit.RecordAsync("two-factor.reset", targetUserId, actingAdministratorId, CancellationToken.None);
        return true;
    }

    internal static async Task ClearAsync(ApplicationDbContext db, Guid userId, CancellationToken cancellationToken)
    {
        await db.LoginChallenges.Where(c => c.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.TwoFactorRecoveryCodes.Where(c => c.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await db.UserTwoFactors.Where(t => t.UserId == userId).ExecuteDeleteAsync(cancellationToken);
    }

    private async Task<bool> AdministratorAcceptedAsync(Guid adminId, Guid targetUserId, string? code, CancellationToken cancellationToken)
    {
        if (adminId == targetUserId || string.IsNullOrWhiteSpace(code))
            return false;

        var row = await db.UserTwoFactors.AsNoTracking()
            .FirstOrDefaultAsync(t => t.UserId == adminId && t.State == UserTwoFactorState.Enabled, cancellationToken);
        return row is not null && await checker.CheckAsync(row, code, cancellationToken) == CodeCheck.Accepted;
    }
}
