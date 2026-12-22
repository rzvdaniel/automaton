using System.Security.Authentication;
using System.Security.Claims;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Authentication;

/// <summary>The browser's refresh token is not the current one: another tab has just replaced it, or it never existed.</summary>
public sealed class RefreshTokenReplacedException(string message, Exception? inner = null) : AuthenticationException(message, inner);

/// <summary>One sign-in to Studio. Its access tokens name it, so an app opened from it can stay signed in exactly as long.</summary>
public static class StudioSession
{
    public const string ClaimType = "automaton_session";

    public static IDictionary<string, string> ClaimsFor(ApplicationUser user, RefreshToken token)
    {
        var claims = PasswordChangeRequirement.ClaimsFor(user);
        if (token.SessionId is { } id) claims[ClaimType] = id.ToString("N");
        return claims;
    }

    /// <summary>Null for an API key, and for an access token from before sessions had an id.</summary>
    public static Guid? Of(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirst(ClaimType)?.Value, out var id) ? id : null;

    public static Task<bool> IsAliveAsync(ApplicationDbContext db, Guid sessionId, Guid userId, CancellationToken cancellationToken) =>
        db.RefreshTokens.AnyAsync(token => token.SessionId == sessionId && token.UserId == userId
            && token.RevokedAt == null && token.Expires > DateTime.UtcNow, cancellationToken);
}
