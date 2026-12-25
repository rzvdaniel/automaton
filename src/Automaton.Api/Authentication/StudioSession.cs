using System.Linq.Expressions;
using System.Security.Authentication;
using System.Security.Claims;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Authentication;

/// <summary>The browser's refresh token is not the current one: another tab has just replaced it, or it never existed.</summary>
public sealed class RefreshTokenReplacedException(string message, Exception? inner = null) : AuthenticationException(message, inner);

/// <summary>One sign-in to Studio. Its access tokens name it, so an app opened from it can stay signed in exactly as long.</summary>
public static class StudioSession
{
    public const string ClaimType = "automaton_session";
    public const string CompanyOriginClaimType = "automaton_company_session";

    public static IDictionary<string, string> ClaimsFor(ApplicationUser user, RefreshToken token)
    {
        var claims = token.SignInOrigin == SignInOrigin.Company ? new Dictionary<string, string> { [CompanyOriginClaimType] = "true" } : PasswordChangeRequirement.ClaimsFor(user);
        if (token.SessionId is { } id) claims[ClaimType] = id.ToString("N");
        return claims;
    }

    /// <summary>Null for an API key, and for an access token from before sessions had an id.</summary>
    public static Guid? Of(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirst(ClaimType)?.Value, out var id) ? id : null;

    /// <summary>Ends these sign-ins, also one that is renewed at the same moment: then its new token is read and revoked too.</summary>
    public static async Task EndAsync(ApplicationDbContext db, Expression<Func<RefreshToken, bool>> which, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var tokens = await db.RefreshTokens.Where(which).Where(token => token.RevokedAt == null).ToListAsync(cancellationToken);
            foreach (var token in tokens.Where(token => !token.Revoked)) token.Revoke();
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException exception) when (attempt < 5 && exception.Entries.All(entry => entry.Entity is RefreshToken))
            {
                foreach (var entry in db.ChangeTracker.Entries<RefreshToken>().ToList()) entry.State = EntityState.Detached;
            }
        }
    }

    public static Task<bool> IsAliveAsync(ApplicationDbContext db, Guid sessionId, Guid userId, CancellationToken cancellationToken) =>
        db.RefreshTokens.AnyAsync(token => token.SessionId == sessionId && token.UserId == userId
            && token.RevokedAt == null && token.Expires > DateTime.UtcNow, cancellationToken);

    public static async Task<bool> MayContinueAsync(ApplicationDbContext db, ClaimsPrincipal caller, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(caller.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId)) return false;
        if (Of(caller) is { } sessionId) return await IsAliveAsync(db, sessionId, userId, cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId, cancellationToken);
        return user is { IsDeleted: false } && !UsersService.IsDisabled(user);
    }

    public static async Task RefuseEndedAsync(TokenValidatedContext context)
    {
        var services = context.HttpContext.RequestServices;
        if (!await MayContinueAsync(services.GetRequiredService<ApplicationDbContext>(), context.Principal!, context.HttpContext.RequestAborted))
            context.Fail("This sign-in has ended.");
    }

    public static async Task RefuseEndedAsync(CookieValidatePrincipalContext context)
    {
        var services = context.HttpContext.RequestServices;
        if (context.Principal is { } caller && !await MayContinueAsync(services.GetRequiredService<ApplicationDbContext>(), caller, context.HttpContext.RequestAborted))
            context.RejectPrincipal();
    }
}
