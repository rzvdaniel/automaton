using System.Security.Claims;
using Automaton.Api.Authentication;
using Automaton.Api.Constants;
using Automaton.Api.Models;
using Automaton.Api.Security;
using Automaton.Api.Services;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Automaton.Api.Controllers;

[Route("api/Account/two-factor")]
[EnableRateLimiting(RateLimitPolicyNames.AuthTwoFactor)]
public class TwoFactorController(
    SecondFactorVerifier verifier,
    LoginChallenges challenges,
    TwoFactorEnrolment enrolment,
    TwoFactorUserRateLimiter userLimiter,
    ConfigurationService configuration) : BaseController
{
    private const string NotAccepted = "Code not accepted.";

    [HttpPost]
    [AllowAnonymous]
    public async Task<ActionResult<LoginResponse>> Verify(TwoFactorChallengeRequest request, CancellationToken cancellationToken)
    {
        var challenge = await challenges.FindOpenAsync(request.Challenge, cancellationToken);
        if (challenge is not null && !userLimiter.TryAcquire(challenge.UserId))
            return TooManyRequests();

        var result = await verifier.VerifyAsync(request.Challenge, request.Kind, request.Code, cancellationToken);
        if (result.Status != SignInStatus.SignedIn || result.Grant is null)
            return Unauthorized(new { message = NotAccepted });

        RefreshTokenCookieService.AppendRefreshToken(HttpContext, result.Grant.RefreshToken, configuration.RefreshTokenLifetime);
        return Ok(LoginResponses.SignedIn(result.Grant));
    }

    [HttpGet]
    [EnableRateLimiting(RateLimitPolicyNames.AuthStateRead)]
    public async Task<ActionResult<TwoFactorStatusResponse>> Status(CancellationToken cancellationToken) =>
        Ok(new TwoFactorStatusResponse { Enabled = await enrolment.IsEnabledAsync(GetUserId(), cancellationToken) });

    [HttpPost("enrol")]
    public async Task<ActionResult<TwoFactorEnrolmentStartResponse>> StartEnrolment(CancellationToken cancellationToken)
    {
        if (!userLimiter.TryAcquire(GetUserId()))
            return TooManyRequests();

        var accountName = User.FindFirst(ClaimTypes.Email)?.Value ?? User.FindFirst(ClaimTypes.Name)?.Value ?? GetUserId().ToString();
        var started = await enrolment.StartAsync(GetUserId(), accountName, cancellationToken);
        return started is null
            ? Conflict(new { message = "Two-factor sign-in is already on." })
            : Ok(new TwoFactorEnrolmentStartResponse { Secret = started.Secret, OtpAuthUri = started.OtpAuthUri });
    }

    [HttpPost("enrol/confirm")]
    public async Task<ActionResult<TwoFactorRecoveryCodesResponse>> ConfirmEnrolment(TwoFactorCodeRequest request, CancellationToken cancellationToken)
    {
        if (!userLimiter.TryAcquire(GetUserId()))
            return TooManyRequests();

        var keep = RefreshTokenCookieService.GetRefreshToken(HttpContext);
        var codes = await enrolment.ConfirmAsync(GetUserId(), request.Code, keep, cancellationToken);
        return codes is null ? BadRequest(new { message = NotAccepted }) : Ok(new TwoFactorRecoveryCodesResponse { RecoveryCodes = codes });
    }

    [HttpPost("recovery-codes")]
    public async Task<ActionResult<TwoFactorRecoveryCodesResponse>> RegenerateRecoveryCodes(TwoFactorCodeRequest request, CancellationToken cancellationToken)
    {
        if (!userLimiter.TryAcquire(GetUserId()))
            return TooManyRequests();

        var codes = await enrolment.RegenerateAsync(GetUserId(), request.Code, cancellationToken);
        return codes is null ? BadRequest(new { message = NotAccepted }) : Ok(new TwoFactorRecoveryCodesResponse { RecoveryCodes = codes });
    }

    [HttpPost("disable")]
    public async Task<IActionResult> Disable(TwoFactorCodeRequest request, CancellationToken cancellationToken)
    {
        if (!userLimiter.TryAcquire(GetUserId()))
            return TooManyRequests();

        var keep = RefreshTokenCookieService.GetRefreshToken(HttpContext);
        return await enrolment.DisableAsync(GetUserId(), request.Code, keep, cancellationToken)
            ? NoContent()
            : BadRequest(new { message = NotAccepted });
    }

    private ObjectResult TooManyRequests()
    {
        Response.Headers.RetryAfter = "60";
        return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Too many requests. Please try again later." });
    }
}
