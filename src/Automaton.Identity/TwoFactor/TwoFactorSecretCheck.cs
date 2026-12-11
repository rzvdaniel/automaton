using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Identity.TwoFactor;

public sealed record TwoFactorSecretCount(int Readable, int Total);

public sealed class TwoFactorSecretCheck(
    ApplicationDbContext db,
    ITwoFactorSecretProtector protector,
    TimeProvider clock,
    TwoFactorOptions options)
{
    private readonly CodeChecker checker = new(db, protector, clock, options);

    public async Task<TwoFactorSecretCount> CountAsync(CancellationToken cancellationToken)
    {
        var secrets = await db.UserTwoFactors.AsNoTracking()
            .Where(t => t.State == UserTwoFactorState.Enabled)
            .Select(t => t.ProtectedSecret)
            .ToListAsync(cancellationToken);
        return new TwoFactorSecretCount(secrets.Count(s => checker.TryReadSecret(s, out _)), secrets.Count);
    }
}
