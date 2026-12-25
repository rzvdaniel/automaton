using Automaton.Api.Entities;

namespace Automaton.Identity.TwoFactor;

public sealed record SessionGrant(string AccessToken, string RefreshToken, DateTime ExpiresAt, Guid UserId = default);

public interface ISessionIssuer
{
    Task<SessionGrant> IssueAsync(Guid userId, SignInOrigin origin, CancellationToken cancellationToken);

    Task RevokeRefreshTokensAsync(Guid userId, string? keepRefreshToken, CancellationToken cancellationToken);
}

public interface ITwoFactorAudit
{
    Task RecordAsync(string action, Guid userId, Guid? actorId, CancellationToken cancellationToken);
}

public interface ITwoFactorSecretProtector
{
    string Protect(string plainText);

    string Unprotect(string protectedText);
}
