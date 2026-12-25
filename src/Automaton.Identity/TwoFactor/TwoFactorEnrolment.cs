using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Identity.TwoFactor;

public sealed record EnrolmentStart(string Secret, string OtpAuthUri);

public sealed class TwoFactorEnrolment(
    ApplicationDbContext db,
    ISessionIssuer sessions,
    ITwoFactorAudit audit,
    ITwoFactorSecretProtector protector,
    TimeProvider clock,
    TwoFactorOptions options)
{
    private readonly CodeChecker checker = new(db, protector, clock, options);

    public Task<bool> IsEnabledAsync(Guid userId, CancellationToken cancellationToken) =>
        db.UserTwoFactors.AnyAsync(t => t.UserId == userId && t.State == UserTwoFactorState.Enabled, cancellationToken);

    public async Task<EnrolmentStart?> StartAsync(Guid userId, string accountName, CancellationToken cancellationToken)
    {
        if (await db.UserTwoFactors.AnyAsync(t => t.UserId == userId && t.State == UserTwoFactorState.Enabled, cancellationToken))
            return null;

        var secret = TotpAlgorithm.Base32Encode(TotpAlgorithm.NewSecret());
        await db.UserTwoFactors.Where(t => t.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        db.UserTwoFactors.Add(new UserTwoFactor { UserId = userId, State = UserTwoFactorState.Pending, ProtectedSecret = protector.Protect(secret) });
        await db.SaveChangesAsync(cancellationToken);

        var issuer = Uri.EscapeDataString(options.IssuerName);
        var label = $"{issuer}:{Uri.EscapeDataString(accountName)}";
        return new EnrolmentStart(secret, $"otpauth://totp/{label}?secret={secret}&issuer={issuer}");
    }

    public async Task<string[]?> ConfirmAsync(Guid userId, string code, string? keepRefreshToken, CancellationToken cancellationToken)
    {
        string[] codes;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var row = await FindAsync(userId, UserTwoFactorState.Pending, cancellationToken);
            if (row is null || await checker.CheckAsync(row, code, cancellationToken) != CodeCheck.Accepted)
                return null;

            await db.UserTwoFactors.Where(t => t.UserId == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.State, UserTwoFactorState.Enabled).SetProperty(t => t.FailedAttempts, 0), cancellationToken);
            codes = await ReplaceRecoveryCodesAsync(userId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await sessions.RevokeRefreshTokensAsync(userId, keepRefreshToken, cancellationToken);
        await audit.RecordAsync("two-factor.enabled", userId, userId, CancellationToken.None);
        return codes;
    }

    public async Task<string[]?> RegenerateAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        string[] codes;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            if (!await AcceptCurrentCodeAsync(userId, code, cancellationToken))
                return null;
            codes = await ReplaceRecoveryCodesAsync(userId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await audit.RecordAsync("two-factor.codes-regenerated", userId, userId, cancellationToken);
        return codes;
    }

    public async Task<bool> DisableAsync(Guid userId, string code, string? keepRefreshToken, CancellationToken cancellationToken)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            if (!await AcceptCurrentCodeAsync(userId, code, cancellationToken))
                return false;
            await TwoFactorReset.ClearAsync(db, userId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await sessions.RevokeRefreshTokensAsync(userId, keepRefreshToken, cancellationToken);
        await audit.RecordAsync("two-factor.disabled", userId, userId, CancellationToken.None);
        return true;
    }

    public async Task<bool> AcceptsCodeOrNeedsNoneAsync(Guid userId, string? code, CancellationToken cancellationToken) =>
        !await IsEnabledAsync(userId, cancellationToken)
        || (!string.IsNullOrWhiteSpace(code) && await AcceptCurrentCodeAsync(userId, code, cancellationToken));

    private Task<UserTwoFactor?> FindAsync(Guid userId, UserTwoFactorState state, CancellationToken cancellationToken)
        => db.UserTwoFactors.AsNoTracking().FirstOrDefaultAsync(t => t.UserId == userId && t.State == state, cancellationToken);

    private async Task<bool> AcceptCurrentCodeAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        var row = await FindAsync(userId, UserTwoFactorState.Enabled, cancellationToken);
        return row is not null && await checker.CheckAsync(row, code, cancellationToken) == CodeCheck.Accepted;
    }

    private async Task<string[]> ReplaceRecoveryCodesAsync(Guid userId, CancellationToken cancellationToken)
    {
        await db.TwoFactorRecoveryCodes.Where(c => c.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        var codes = Enumerable.Range(0, options.RecoveryCodeCount).Select(_ => RecoveryCodes.New()).ToArray();
        db.TwoFactorRecoveryCodes.AddRange(codes.Select(c => new TwoFactorRecoveryCode
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CodeHash = RecoveryCodes.HashOf(c)
        }));
        await db.SaveChangesAsync(cancellationToken);
        return codes;
    }
}
