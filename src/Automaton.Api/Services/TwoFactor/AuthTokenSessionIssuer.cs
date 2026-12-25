using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Identity;

namespace Automaton.Api.Services;

public sealed class AuthTokenSessionIssuer(
    AuthTokenService authTokens,
    UsersService users,
    UserManager<ApplicationUser> userManager,
    ApplicationDbContext db,
    ConfigurationService configuration) : ISessionIssuer
{
    public async Task<SessionGrant> IssueAsync(Guid userId, SignInOrigin origin, CancellationToken cancellationToken)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null || user.IsDeleted || UsersService.IsDisabled(user))
            throw new InvalidCredentialsException();

        await users.MarkSuccessfulLoginAsync(user);
        var jwt = await authTokens.IssueForUserAsync(user, origin, configuration.RefreshTokenLifetime, cancellationToken);
        return new SessionGrant(jwt.AccessToken, jwt.RefreshToken, DateTimeOffset.FromUnixTimeSeconds(jwt.Expires).UtcDateTime, user.Id);
    }

    public Task RevokeRefreshTokensAsync(Guid userId, string? keepRefreshToken, CancellationToken cancellationToken) =>
        StudioSession.EndAsync(db, token => token.UserId == userId && token.Token != keepRefreshToken, CancellationToken.None);
}
