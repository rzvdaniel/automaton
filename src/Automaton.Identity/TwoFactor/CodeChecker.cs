using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Identity.TwoFactor;

internal enum CodeCheck
{
    Accepted,
    Wrong,
    Undecryptable
}

internal sealed class CodeChecker(
    ApplicationDbContext db,
    ITwoFactorSecretProtector protector,
    TimeProvider clock,
    TwoFactorOptions options)
{
    public async Task<CodeCheck> CheckAsync(UserTwoFactor row, string? code, CancellationToken cancellationToken)
    {
        if (!TryReadSecret(row.ProtectedSecret, out var secret))
            return CodeCheck.Undecryptable;

        var step = MatchingStep(secret, code, row.LastAcceptedTimeStep);
        if (step is null)
            return CodeCheck.Wrong;

        var accepted = await AcceptStepAsync(row.UserId, row.State, step.Value, cancellationToken);
        return accepted ? CodeCheck.Accepted : CodeCheck.Wrong;
    }

    public bool TryReadSecret(string protectedSecret, out byte[] secret)
    {
        try
        {
            secret = TotpAlgorithm.Base32Decode(protector.Unprotect(protectedSecret));
            return secret.Length > 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            secret = [];
            return false;
        }
    }

    private long? MatchingStep(byte[] secret, string? code, long? lastAccepted)
    {
        var candidate = (code ?? string.Empty).Replace(" ", "");
        var current = TotpAlgorithm.TimeStep(clock.GetUtcNow());
        long? match = null;
        for (var step = current - options.SkewSteps; step <= current + options.SkewSteps; step++)
        {
            var equal = TotpAlgorithm.CodesEqual(TotpAlgorithm.Code(secret, step), candidate);
            if (equal && (lastAccepted is null || step > lastAccepted))
                match = step;
        }

        return match;
    }

    private async Task<bool> AcceptStepAsync(Guid userId, UserTwoFactorState state, long step, CancellationToken cancellationToken)
    {
        var changed = await db.UserTwoFactors
            .Where(t => t.UserId == userId && t.State == state && (t.LastAcceptedTimeStep == null || t.LastAcceptedTimeStep < step))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastAcceptedTimeStep, step), cancellationToken);
        return changed == 1;
    }
}
