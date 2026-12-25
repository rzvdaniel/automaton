using System.Security.Cryptography;
using System.Text;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Identity.TwoFactor;

public sealed class LoginChallenges(ApplicationDbContext db, TimeProvider clock, TwoFactorOptions options)
{
    public const string SignInPurpose = "signin";

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public async Task<string> IssueAsync(Guid userId, SignInOrigin origin, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await db.LoginChallenges
            .Where(c => c.UserId == userId && (c.ExpiresAt <= now || c.ConsumedAt != null))
            .ExecuteDeleteAsync(cancellationToken);

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.LoginChallenges.Add(new LoginChallenge
        {
            Id = Guid.NewGuid(),
            TokenHash = Hash(token),
            UserId = userId,
            Purpose = SignInPurpose,
            SignInOrigin = origin,
            ExpiresAt = now + options.ChallengeLifetime
        });
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    public Task<LoginChallenge?> FindOpenAsync(string token, CancellationToken cancellationToken)
    {
        var hash = Hash(token);
        var now = clock.GetUtcNow().UtcDateTime;
        return db.LoginChallenges.AsNoTracking().FirstOrDefaultAsync(
            c => c.TokenHash == hash && c.Purpose == SignInPurpose && c.ConsumedAt == null && c.ExpiresAt > now && c.Attempts < options.MaxAttemptsPerChallenge,
            cancellationToken);
    }

    public async Task<bool> TryConsumeAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var max = options.MaxAttemptsPerChallenge;
        var changed = await db.LoginChallenges
            .Where(c => c.Id == challengeId && c.Purpose == SignInPurpose && c.ConsumedAt == null && c.ExpiresAt > now && c.Attempts < max
                && db.UserTwoFactors.Any(t => t.UserId == c.UserId && t.State == UserTwoFactorState.Enabled))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, now), cancellationToken);
        return changed == 1;
    }

    public async Task RecordFailureAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await db.LoginChallenges
            .Where(c => c.Id == challengeId && c.ConsumedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Attempts, c => c.Attempts + 1), cancellationToken);
        await db.LoginChallenges
            .Where(c => c.Id == challengeId && c.ConsumedAt == null && c.Attempts >= options.MaxAttemptsPerChallenge)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, now), cancellationToken);
    }
}
