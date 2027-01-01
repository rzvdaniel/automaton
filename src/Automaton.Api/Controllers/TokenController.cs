using Automaton.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Authentication;
using Automaton.Api.Services;
using Automaton.Api.Constants;
using Automaton.Api.Application.Commands;
using Automaton.Api.Application.Commands.Handlers;
using Automaton.Api.Security;
using Automaton.Api.Application.Queries;
using Automaton.Api.Application.Queries.Handlers;

namespace Automaton.Api.Controllers;

[Route("api/[controller]/[action]")]
public class TokenController : BaseController
{
    private readonly ConfigurationService configurationService;
    public TokenController(ConfigurationService configurationService)
    {
        this.configurationService = configurationService;
    }

    [HttpPost]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicyNames.AuthRefreshToken)]
    public async Task<IActionResult> RefreshAccessToken(RefreshAccessTokenCommand command, [FromServices] RefreshAccessTokenQueryHandler handler, CancellationToken cancellationToken)
    {
        try
        {
            var refreshToken = command.Token ?? RefreshTokenCookieService.GetRefreshToken(HttpContext);
            if (!LooksLikeRefreshToken(refreshToken))
            {
                RefreshTokenCookieService.ClearRefreshToken(HttpContext);
                return Unauthorized();
            }

            var refreshAccessTokenQuery = new RefreshAccessTokenQuery(configurationService.RefreshTokenLifetime, refreshToken);
            var jwt = await handler.Handle(refreshAccessTokenQuery, cancellationToken);
            RefreshTokenCookieService.AppendRefreshToken(HttpContext, jwt.RefreshToken, configurationService.RefreshTokenLifetime);
            jwt.RefreshToken = string.Empty;

            return Ok(jwt);
        }
        catch (RefreshTokenReplacedException)
        {
            // The browser may already hold the cookie another tab has just received, and clearing it would sign out every tab.
            return Unauthorized();
        }
        catch (AuthenticationException)
        {
            RefreshTokenCookieService.ClearRefreshToken(HttpContext);
            return Unauthorized();
        }
    }

    // Issued tokens are base64 of 32 random bytes. Anything else (NUL bytes, huge strings) can never match, and
    // must not reach the database, where it can raise an error that surfaces as a 500.
    private static bool LooksLikeRefreshToken([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? token) =>
        !string.IsNullOrWhiteSpace(token)
        && token.Length <= 128
        && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '-' or '_');

    [HttpPost]
    public async Task<IActionResult> RevokeAccessToken(RevokeAccessTokenCommand command, [FromServices] RevokeAccessTokenCommandHandler handler, CancellationToken ct)
    {
        await handler.Handle(command, ct);

        return NoContent();
    }

    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> RevokeRefreshToken(RevokeRefreshTokenCommand command, [FromServices] RevokeRefreshTokenCommandHandler handler, CancellationToken ct)
    {
        var refreshToken = command.Token ?? RefreshTokenCookieService.GetRefreshToken(HttpContext);
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            RefreshTokenCookieService.ClearRefreshToken(HttpContext);
            return NoContent();
        }

        if (User.Identity?.IsAuthenticated == true)
        {
            command.UserId = GetUserId();
        }

        command.Token = refreshToken;
        await handler.Handle(command, ct);
        RefreshTokenCookieService.ClearRefreshToken(HttpContext);

        return NoContent();
    }

    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> Logout([FromServices] RevokeRefreshTokenCommandHandler handler, CancellationToken ct)
    {
        var refreshToken = RefreshTokenCookieService.GetRefreshToken(HttpContext);
        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            var userId = User.Identity?.IsAuthenticated == true ? GetUserId() : Guid.Empty;
            await handler.Handle(new RevokeRefreshTokenCommand(userId, refreshToken), ct);
        }

        RefreshTokenCookieService.ClearRefreshToken(HttpContext);
        return NoContent();
    }
}
