using Automaton.Api.Services.Interfaces;
using Automaton.Identity.CompanySignIn;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanyTestEvents : OpenIdConnectEvents
{
    public const string SettingsItem = "settings";
    public const string UserItem = "user";
    private const string NonceMismatch = "The answer did not match the sign-in that was started (nonce).";
    public const string UpdatedItem = "updated";

    public CompanyTestEvents()
    {
        OnRedirectToIdentityProvider = context =>
        {
            if (context.Properties.Items.TryGetValue("hd", out var domain) && !string.IsNullOrEmpty(domain))
                context.ProtocolMessage.SetParameter("hd", domain);
            context.ProtocolMessage.Prompt = "select_account";
            return Task.CompletedTask;
        };
        OnTokenValidated = FinishAsync;
        OnRemoteFailure = FailAsync;
    }

    private static async Task FinishAsync(TokenValidatedContext context)
    {
        var services = context.HttpContext.RequestServices;
        var token = context.HttpContext.RequestAborted;
        var store = services.GetRequiredService<CompanySettingsStore>();
        var waiting = await store.GetWaitingAsync(token);
        var error = Check(context, waiting);

        await Complete(context.HttpContext, store, waiting, error, token);
        context.Response.Redirect(CompanyStudioAddress.Url(context.HttpContext, $"{CompanySignInPaths.TestReturn}?test={(error is null ? "passed" : "failed")}"));
        context.HandleResponse();
    }

    private static string? Check(TokenValidatedContext context, Entities.CompanySignInSettings? waiting)
    {
        if (waiting is null || !StartedForThese(context.Properties?.Items, waiting))
            return "The settings changed while the test ran. Test again.";
        if (!CompanySettingsRules.TryParseProvider(waiting.Provider, out var provider)) return "The provider is not valid.";

        var claims = ReadClaims(context.Principal);
        claims.TryGetValue("nonce", out var tokenNonce);
        if (string.IsNullOrEmpty(context.Nonce) || context.Nonce != tokenNonce) return NonceMismatch;
        var result = CompanyClaimsValidator.Validate(new CompanyServerSettings(provider, waiting.TenantOrDomain), claims);
        return result.Accepted ? null : Describe(result.Refusal);
    }

    private static bool StartedForThese(IDictionary<string, string?>? items, Entities.CompanySignInSettings waiting) =>
        items is not null
        && items.TryGetValue(SettingsItem, out var id) && id == waiting.Id.ToString("N")
        && items.TryGetValue(UpdatedItem, out var updated) && updated == waiting.UpdatedAt.Ticks.ToString();

    private static async Task FailAsync(RemoteFailureContext context)
    {
        var token = context.HttpContext.RequestAborted;
        var store = context.HttpContext.RequestServices.GetRequiredService<CompanySettingsStore>();
        var waiting = await store.GetWaitingAsync(token);
        if (waiting is null || !StartedForThese(context.Properties?.Items, waiting))
        {
            context.Response.Redirect(CompanyStudioAddress.Url(context.HttpContext, $"{CompanySignInPaths.TestReturn}?test=failed"));
            context.HandleResponse();
            return;
        }
        await Complete(context.HttpContext, store, waiting, Describe(context.Failure), token);
        context.Response.Redirect(CompanyStudioAddress.Url(context.HttpContext, $"{CompanySignInPaths.TestReturn}?test=failed"));
        context.HandleResponse();
    }

    private static async Task Complete(HttpContext http, CompanySettingsStore store, Entities.CompanySignInSettings? waiting, string? error, CancellationToken token)
    {
        if (waiting is null) return;
        int? unlinked = null;
        if (error is null) unlinked = await store.PromoteWaitingAsync(waiting.Id, token);
        else await store.RecordTestAsync(waiting.Id, false, error, token);
        var audit = http.RequestServices.GetRequiredService<IAuditEventService>();
        await audit.WriteAsync(
            error is null ? "CompanySignIn.TestPassed" : "CompanySignIn.TestFailed", "CompanySignIn", waiting.Id,
            error is null ? "Company sign-in settings tested and put in use." : "Company sign-in test failed.",
            new { waiting.Provider, waiting.TenantOrDomain, reason = error, peopleUnlinked = unlinked }, error is null ? "Success" : "Failure", false, token);
    }

    private static Dictionary<string, string> ReadClaims(System.Security.Claims.ClaimsPrincipal? principal)
    {
        var claims = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var claim in principal?.Claims ?? [])
            claims.TryAdd(claim.Type, claim.Value);
        return claims;
    }

    private static string Describe(CompanyRefusal refusal) => refusal switch
    {
        CompanyRefusal.OtherTenant => "The sign-in came from another tenant or domain than the one saved.",
        CompanyRefusal.Guest => "The test account is a guest of the tenant.",
        _ => "The provider did not return the identity claims Automaton needs."
    };

    private static string Describe(Exception? failure)
    {
        if (CompanyStudioAddress.ProviderUnreachable(failure)) return "The provider could not be reached.";
        var message = failure?.Message ?? string.Empty;
        if (message.Contains("State", StringComparison.OrdinalIgnoreCase) || message.Contains("correlation", StringComparison.OrdinalIgnoreCase))
            return "The answer did not match the sign-in that was started (state).";
        if (message.Contains("nonce", StringComparison.OrdinalIgnoreCase))
            return NonceMismatch;
        return "The provider refused the sign-in. Check the client ID, client secret and tenant.";
    }
}
