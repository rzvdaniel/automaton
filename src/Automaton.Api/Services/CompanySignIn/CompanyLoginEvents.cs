using Automaton.Api.Services.Interfaces;
using Automaton.Identity.CompanySignIn;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanyLoginEvents : OpenIdConnectEvents
{
    public const string FlowItem = "flow";
    public const string SignInFlow = "signin";
    public const string LinkFlow = "link";
    public const string UserItem = "user";
    public const string SessionItem = "session";
    public const string UpdatedItem = "updated";
    public const string DomainItem = "hd";
    public const string ConsentItem = "consent";

    public CompanyLoginEvents()
    {
        OnRedirectToIdentityProvider = context =>
        {
            if (context.Properties.Items.TryGetValue(DomainItem, out var domain) && !string.IsNullOrEmpty(domain))
            {
                context.ProtocolMessage.SetParameter("hd", domain);
                context.ProtocolMessage.SetParameter("access_type", "offline");
            }
            context.ProtocolMessage.Prompt = context.Properties.Items.ContainsKey(ConsentItem) ? "consent" : "select_account";
            return Task.CompletedTask;
        };
        OnTokenValidated = FinishAsync;
        OnRemoteFailure = FailAsync;
    }

    private static async Task FinishAsync(TokenValidatedContext context)
    {
        var http = context.HttpContext;
        var token = http.RequestAborted;
        var items = context.Properties?.Items ?? new Dictionary<string, string?>();
        var isLink = items.TryGetValue(FlowItem, out var flow) && flow == LinkFlow;
        var outcome = await Decide(context, items, token);
        var again = false;
        if (outcome.Accepted && !isLink && !await http.RequestServices.GetRequiredService<CompanyAccountLinker>().HasProviderTokenAsync(outcome.UserId!.Value, token))
        {
            again = !items.ContainsKey(ConsentItem);
            if (!again) outcome = CompanyOutcome.Refused("no-provider-refresh-token");
        }

        await Audit(http, isLink, outcome, token);
        context.Response.Redirect(again ? CompanySignInPaths.Start + "?consent=true" : await ReturnUrl(http, isLink, outcome, token));
        context.HandleResponse();
    }

    private static async Task<CompanyOutcome> Decide(TokenValidatedContext context, IDictionary<string, string?> items, CancellationToken token)
    {
        var services = context.HttpContext.RequestServices;
        var settings = await services.GetRequiredService<CompanySettingsStore>().GetWorkingAsync(token);
        if (settings is null || !items.TryGetValue(UpdatedItem, out var updated) || updated != settings.UpdatedAt.Ticks.ToString())
            return CompanyOutcome.Refused("settings-changed");
        if (!CompanySettingsRules.TryParseProvider(settings.Provider, out var provider)) return CompanyOutcome.Refused("provider-not-valid");

        var claims = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var claim in context.Principal?.Claims ?? []) claims.TryAdd(claim.Type, claim.Value);
        claims.TryGetValue("nonce", out var tokenNonce);
        if (string.IsNullOrEmpty(context.Nonce) || context.Nonce != tokenNonce) return CompanyOutcome.Refused("nonce-mismatch");
        var result = CompanyClaimsValidator.Validate(new CompanyServerSettings(provider, settings.TenantOrDomain), claims);
        if (!result.Accepted) return CompanyOutcome.Refused(result.Refusal switch
        {
            CompanyRefusal.OtherTenant => "other-tenant",
            CompanyRefusal.Guest => "guest",
            _ => "missing-identity"
        });

        var linker = services.GetRequiredService<CompanyAccountLinker>();
        var refreshToken = context.TokenEndpointResponse?.RefreshToken;
        if (items.TryGetValue(FlowItem, out var flow) && flow == LinkFlow) return await Link(linker, result.Identity!, items, refreshToken, token);
        return await linker.SignInAsync(result.Identity!, refreshToken, token);
    }

    private static Task<CompanyOutcome> Link(CompanyAccountLinker linker, CompanyIdentity identity, IDictionary<string, string?> items, string? refreshToken, CancellationToken token)
    {
        if (items.TryGetValue(UserItem, out var user) && Guid.TryParseExact(user, "N", out var userId)
            && items.TryGetValue(SessionItem, out var session) && Guid.TryParseExact(session, "N", out var sessionId))
            return linker.LinkSignedInAsync(identity, userId, sessionId, refreshToken, token);
        return Task.FromResult(CompanyOutcome.Refused("link-request-incomplete"));
    }

    private static async Task<string> ReturnUrl(HttpContext http, bool isLink, CompanyOutcome outcome, CancellationToken token)
    {
        if (isLink) return CompanyStudioAddress.Url(http, $"{CompanySignInPaths.AccountReturn}?company={(outcome.Accepted ? "linked" : "refused")}");
        if (!outcome.Accepted) return CompanyStudioAddress.Url(http, $"{CompanySignInPaths.SignInReturn}?company=refused");

        var ticket = await http.RequestServices.GetRequiredService<CompanyTickets>().IssueAsync(outcome.UserId!.Value, token);
        http.Response.Cookies.Append(CompanySignInPaths.TicketCookie, ticket, new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/api/Account/company",
            MaxAge = TimeSpan.FromMinutes(1)
        });
        return CompanyStudioAddress.Url(http, $"{CompanySignInPaths.SignInReturn}?company=ticket");
    }

    private static Task Audit(HttpContext http, bool isLink, CompanyOutcome outcome, CancellationToken token) =>
        http.RequestServices.GetRequiredService<IAuditEventService>().WriteAsync(
            outcome.Accepted ? "CompanySignIn.Accepted" : "CompanySignIn.Refused", "CompanySignIn", outcome.UserId,
            outcome.Accepted ? "Company sign-in accepted." : "Company sign-in refused.",
            new { flow = isLink ? LinkFlow : SignInFlow, reason = outcome.RefusalReason },
            outcome.Accepted ? "Success" : "Failure", false, token);

    private static async Task FailAsync(RemoteFailureContext context)
    {
        var isLink = context.Properties?.Items.TryGetValue(FlowItem, out var flow) == true && flow == LinkFlow;
        var unreachable = CompanyStudioAddress.ProviderUnreachable(context.Failure);
        await Audit(context.HttpContext, isLink, CompanyOutcome.Refused(unreachable ? "provider-not-reachable" : "provider-answer-not-accepted"), context.HttpContext.RequestAborted);
        context.Response.Redirect(CompanyStudioAddress.Url(context.HttpContext, $"{(isLink ? CompanySignInPaths.AccountReturn : CompanySignInPaths.SignInReturn)}?company={(unreachable ? "unavailable" : "refused")}"));
        context.HandleResponse();
    }
}
