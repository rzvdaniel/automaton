using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed class AuthTokenSessionIssuer(
    AuthTokenService authTokens,
    UsersService users,
    UserManager<ApplicationUser> userManager,
    ApplicationDbContext db,
    ConfigurationService configuration) : ISessionIssuer
{
    public async Task<SessionGrant> IssueAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null || user.IsDeleted)
            throw new InvalidCredentialsException();

        await users.MarkSuccessfulLoginAsync(user);
        var jwt = await authTokens.IssueForUserAsync(user, configuration.RefreshTokenLifetime, cancellationToken);
        return new SessionGrant(jwt.AccessToken, jwt.RefreshToken, DateTimeOffset.FromUnixTimeSeconds(jwt.Expires).UtcDateTime, user.Id);
    }

    public async Task RevokeRefreshTokensAsync(Guid userId, string? keepRefreshToken, CancellationToken cancellationToken)
    {
        var tokens = await db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null && t.Token != keepRefreshToken)
            .ToListAsync(cancellationToken);
        foreach (var token in tokens)
            token.Revoke();
        await db.SaveChangesAsync(cancellationToken);
    }
}
