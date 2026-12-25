using Automaton.Api.Security;
using Automaton.Api.Authentication;
using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Automaton.Api.Services;
using Automaton.Api.Services.CompanySignIn;
using Automaton.Api.Services.Interfaces;
using Automaton.Identity.CompanySignIn;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Controllers;

[ApiController]
[EnableRateLimiting(RateLimitPolicyNames.AuthCompanySignIn)]
public sealed class CompanySignInController(
    CompanySettingsStore store,
    CompanyLinkTicket linkTickets,
    CompanyTickets tickets,
    SecondFactorVerifier verifier,
    TwoFactorEnrolment twoFactor,
    ConfigurationService configuration,
    CompanyLinkAdministration links,
    IAuditEventService audit,
    ApplicationDbContext db) : ControllerBase
{
    [HttpGet(CompanySignInPaths.Start)]
    [AllowAnonymous]
    public async Task<IActionResult> Start([FromQuery] bool consent, CancellationToken token)
    {
        var properties = await StartPropertiesAsync(CompanyLoginEvents.SignInFlow, CompanySignInPaths.SignInReturn, token);
        if (consent && properties is not null) properties.Items[CompanyLoginEvents.ConsentItem] = "1";
        return properties is null ? NotFound() : await ChallengeAsync(properties, CompanySignInPaths.SignInReturn, CompanyLoginEvents.SignInFlow, token);
    }

    [HttpGet(CompanySignInPaths.Provider)]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicyNames.AuthStateRead)]
    public async Task<ActionResult<CompanySignInPublicInfo>> PublicInfo(CancellationToken token) =>
        await store.GetWorkingAsync(token) is { } working ? Ok(new CompanySignInPublicInfo(true, working.Provider, working.RequireForEveryone)) : Ok(new CompanySignInPublicInfo(false, "", false));

    [HttpGet(CompanySignInPaths.LinkRequest)]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicyNames.AuthStateRead)]
    public async Task<ActionResult<CompanyLinkOwnStatus>> LinkStatus(CancellationToken token)
    {
        var userId = Guid.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var id) ? id : Guid.Empty;
        if (userId == Guid.Empty) return NotFound();
        if (await store.GetWorkingAsync(token) is null) return Ok(new CompanyLinkOwnStatus(false, false, true));
        var status = await links.StatusAsync(userId, token);
        return Ok(new CompanyLinkOwnStatus(true, status.Linked, status.PasswordAllowed));
    }

    [HttpPost(CompanySignInPaths.LinkRequest)]
    [Authorize]
    public async Task<IActionResult> RequestLink([FromBody] CompanyLinkRequest request, CancellationToken token)
    {
        var userId = Guid.TryParse(User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var id) ? id : Guid.Empty;
        if (userId == Guid.Empty || StudioSession.Of(User) is not { } sessionId) return Unauthorized();
        if (await store.GetWorkingAsync(token) is null) return NotFound();
        if (!await twoFactor.AcceptsCodeOrNeedsNoneAsync(userId, request.Code, token))
            return BadRequest(new { error = "Enter a valid two-factor code." });

        var binding = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Response.Cookies.Append(CompanySignInPaths.LinkBindingCookie, binding, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/api/Account/company",
            MaxAge = TimeSpan.FromMinutes(5),
        });
        var ticket = linkTickets.Issue(new CompanyLinkTicketContent(userId, sessionId, binding));
        return Ok(new CompanyLinkStart($"{CompanySignInPaths.LinkStart}?ticket={Uri.EscapeDataString(ticket)}"));
    }

    [HttpGet(CompanySignInPaths.LinkStart)]
    [AllowAnonymous]
    public async Task<IActionResult> StartLink([FromQuery] string? ticket, CancellationToken token)
    {
        var content = linkTickets.Read(ticket);
        var binding = Request.Cookies[CompanySignInPaths.LinkBindingCookie];
        Response.Cookies.Delete(CompanySignInPaths.LinkBindingCookie, new CookieOptions { Path = "/api/Account/company" });
        if (content is null || string.IsNullOrEmpty(binding) || !BindingMatches(binding, content.Binding) || !await StudioSession.IsAliveAsync(db, content.SessionId, content.UserId, token)) return NotFound();
        var properties = await StartPropertiesAsync(CompanyLoginEvents.LinkFlow, CompanySignInPaths.AccountReturn, token);
        if (properties is null) return NotFound();
        properties.Items[CompanyLoginEvents.UserItem] = content.UserId.ToString("N");
        properties.Items[CompanyLoginEvents.SessionItem] = content.SessionId.ToString("N");
        return await ChallengeAsync(properties, CompanySignInPaths.AccountReturn, CompanyLoginEvents.LinkFlow, token);
    }

    [HttpPost(CompanySignInPaths.Exchange)]
    [AllowAnonymous]
    public async Task<ActionResult<LoginResponse>> Exchange(CancellationToken token)
    {
        var ticket = Request.Cookies[CompanySignInPaths.TicketCookie];
        Response.Cookies.Delete(CompanySignInPaths.TicketCookie, new CookieOptions { Path = "/api/Account/company" });
        var userId = await tickets.RedeemAsync(ticket, token);
        if (userId is null || !await db.UserCompanyLinks.AnyAsync(l => l.UserId == userId && !l.ProviderUserId.StartsWith(UserCompanyLink.UnlinkedPrefix), token)) return Unauthorized();

        var result = await verifier.BeginSignInAsync(userId.Value, SignInOrigin.Company, token);
        if (result.Status == SignInStatus.Challenge) return Ok(LoginResponses.Challenge(result.ChallengeToken!));
        if (result.Status == SignInStatus.Refused) return Unauthorized();

        RefreshTokenCookieService.AppendRefreshToken(HttpContext, result.Grant!.RefreshToken, configuration.RefreshTokenLifetime);
        return Ok(LoginResponses.SignedIn(result.Grant));
    }

    private async Task<IActionResult> ChallengeAsync(AuthenticationProperties properties, string returnPath, string flow, CancellationToken token)
    {
        try
        {
            await HttpContext.ChallengeAsync(CompanySignInPaths.LoginScheme, properties);
            return new EmptyResult();
        }
        catch (Exception failure) when (!Response.HasStarted && CompanyStudioAddress.ProviderUnreachable(failure))
        {
            await audit.WriteAsync("CompanySignIn.Refused", "CompanySignIn", null, "Company sign-in refused.",
                new { flow, reason = "provider-not-reachable" }, "Failure", false, token);
            return Redirect(CompanyStudioAddress.Url(HttpContext, $"{returnPath}?company=unavailable"));
        }
    }

    private static bool BindingMatches(string presented, string expected) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(presented), System.Text.Encoding.UTF8.GetBytes(expected));

    private async Task<AuthenticationProperties?> StartPropertiesAsync(string flow, string returnUrl, CancellationToken token)
    {
        var working = await store.GetWorkingAsync(token);
        if (working is null) return null;
        var properties = new AuthenticationProperties { RedirectUri = CompanyStudioAddress.Url(HttpContext, returnUrl) };
        properties.Items[CompanyLoginEvents.FlowItem] = flow;
        properties.Items[CompanyLoginEvents.UpdatedItem] = working.UpdatedAt.Ticks.ToString();
        if (CompanySettingsRules.TryParseProvider(working.Provider, out var provider) && provider == CompanyProvider.Google)
            properties.Items[CompanyLoginEvents.DomainItem] = working.TenantOrDomain;
        return properties;
    }
}
