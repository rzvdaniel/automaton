using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Identity.TwoFactor;

public enum SignInStatus
{
    SignedIn,
    Challenge,
    Refused
}

public sealed record SignInResult(SignInStatus Status, SessionGrant? Grant = null, string? ChallengeToken = null)
{
    public static readonly string[] Methods = [SecondFactorVerifier.TotpKind, SecondFactorVerifier.RecoveryKind];

    public static SignInResult Refused { get; } = new(SignInStatus.Refused);
}

public sealed class SecondFactorVerifier(
    ApplicationDbContext db,
    LoginChallenges challenges,
    ISessionIssuer sessions,
    ITwoFactorAudit audit,
    ITwoFactorSecretProtector protector,
    TimeProvider clock,
    TwoFactorOptions options)
{
    public const string TotpKind = "totp";
    public const string RecoveryKind = "recoverycode";

    private readonly CodeChecker checker = new(db, protector, clock, options);

    public async Task<SignInResult> BeginSignInAsync(Guid userId, SignInOrigin origin, CancellationToken cancellationToken)
    {
        try
        {
            var enabled = await db.UserTwoFactors.AsNoTracking()
                .AnyAsync(t => t.UserId == userId && t.State == UserTwoFactorState.Enabled, cancellationToken);
            if (!enabled)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var grant = await sessions.IssueAsync(userId, origin, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new SignInResult(SignInStatus.SignedIn, grant);
            }

            var token = await challenges.IssueAsync(userId, origin, cancellationToken);
            return new SignInResult(SignInStatus.Challenge, ChallengeToken: token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SignInResult.Refused;
        }
    }

    public async Task<SignInResult> VerifyAsync(string challengeToken, string kind, string code, CancellationToken cancellationToken)
    {
        try
        {
            return await VerifyCoreAsync(challengeToken, kind, code, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SignInResult.Refused;
        }
    }

    private async Task<SignInResult> VerifyCoreAsync(string challengeToken, string kind, string code, CancellationToken cancellationToken)
    {
        if (kind != TotpKind && kind != RecoveryKind)
            return SignInResult.Refused;

        var challenge = await challenges.FindOpenAsync(challengeToken, cancellationToken);
        var row = challenge is null ? null : await db.UserTwoFactors.AsNoTracking()
            .FirstOrDefaultAsync(t => t.UserId == challenge.UserId && t.State == UserTwoFactorState.Enabled, cancellationToken);
        if (challenge is null || row is null)
            return SignInResult.Refused;

        var now = clock.GetUtcNow().UtcDateTime;
        if (kind == TotpKind && row.DelayUntil > now)
            return SignInResult.Refused;

        var (outcome, grant) = await TryAcceptAsync(challenge, row, kind, code, cancellationToken);
        if (outcome == CodeCheck.Accepted)
        {
            await audit.RecordAsync(kind == RecoveryKind ? "two-factor.recovery-code-used" : "two-factor.sign-in", row.UserId, null, cancellationToken);
            return new SignInResult(SignInStatus.SignedIn, grant);
        }

        await HandleRefusalAsync(challenge, row.UserId, outcome, cancellationToken);
        return SignInResult.Refused;
    }

    // The sign-in is made in the transaction that uses up the challenge, so ending all sign-ins sees either one or the other.
    private async Task<(CodeCheck? Outcome, SessionGrant? Grant)> TryAcceptAsync(LoginChallenge challenge, UserTwoFactor row, string kind, string code, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await challenges.TryConsumeAsync(challenge.Id, cancellationToken))
            return (null, null);

        var outcome = kind == RecoveryKind
            ? await UseRecoveryCodeAsync(row.UserId, code, cancellationToken)
            : await checker.CheckAsync(row, code, cancellationToken);
        if (outcome != CodeCheck.Accepted)
            return (outcome, null);

        await db.UserTwoFactors.Where(t => t.UserId == row.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.FailedAttempts, 0).SetProperty(t => t.DelayUntil, (DateTime?)null), cancellationToken);
        var grant = await sessions.IssueAsync(row.UserId, challenge.SignInOrigin, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (outcome, grant);
    }

    private async Task<CodeCheck> UseRecoveryCodeAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        var hash = RecoveryCodes.HashOf(code);
        var now = clock.GetUtcNow().UtcDateTime;
        var changed = await db.TwoFactorRecoveryCodes
            .Where(c => c.UserId == userId && c.CodeHash == hash && c.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), cancellationToken);
        return changed == 1 ? CodeCheck.Accepted : CodeCheck.Wrong;
    }

    private async Task HandleRefusalAsync(LoginChallenge challenge, Guid userId, CodeCheck? outcome, CancellationToken cancellationToken)
    {
        if (outcome == CodeCheck.Undecryptable)
            await audit.RecordAsync("two-factor.secret-undecryptable", userId, null, cancellationToken);
        else if (outcome == CodeCheck.Wrong)
            await RecordFailureAsync(challenge, userId, cancellationToken);
    }

    private async Task RecordFailureAsync(LoginChallenge challenge, Guid userId, CancellationToken cancellationToken)
    {
        await audit.RecordAsync("two-factor.failed", userId, null, cancellationToken);
        await challenges.RecordFailureAsync(challenge.Id, cancellationToken);
        await db.UserTwoFactors.Where(t => t.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.FailedAttempts, t => t.FailedAttempts + 1), cancellationToken);
        var failed = await db.UserTwoFactors.Where(t => t.UserId == userId).Select(t => t.FailedAttempts).FirstOrDefaultAsync(cancellationToken);
        if (failed < options.FailuresBeforeDelay)
            return;

        var factor = Math.Pow(2, Math.Min(failed - options.FailuresBeforeDelay, 20));
        var delay = TimeSpan.FromTicks((long)Math.Min(options.DelayBase.Ticks * factor, options.DelayMax.Ticks));
        var until = clock.GetUtcNow().UtcDateTime + delay;
        await db.UserTwoFactors.Where(t => t.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.DelayUntil, (DateTime?)until), cancellationToken);
    }
}
