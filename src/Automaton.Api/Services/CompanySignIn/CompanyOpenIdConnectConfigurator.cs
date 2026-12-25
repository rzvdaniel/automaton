using Automaton.Api.Data;
using Automaton.Identity.CompanySignIn;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanyOpenIdConnectConfigurator(IServiceScopeFactory scopes, IOptions<CompanySignInOptions> options)
    : IConfigureNamedOptions<OpenIdConnectOptions>
{
    private const string Unconfigured = "https://company-sign-in.invalid";

    public void Configure(OpenIdConnectOptions target) { }

    public void Configure(string? name, OpenIdConnectOptions target)
    {
        if (name != CompanySignInPaths.TestScheme && name != CompanySignInPaths.LoginScheme) return;
        var isTest = name == CompanySignInPaths.TestScheme;
        target.CallbackPath = isTest ? CompanySignInPaths.TestCallback : CompanySignInPaths.Callback;
        target.ResponseType = "code";
        target.UsePkce = true;
        target.MapInboundClaims = false;
        target.SaveTokens = false;
        target.GetClaimsFromUserInfoEndpoint = false;
        target.Scope.Clear();
        foreach (var scope in new[] { "openid", "profile", "email", "offline_access" }) target.Scope.Add(scope);
        target.Events = isTest ? new CompanyTestEvents() : new CompanyLoginEvents();
        target.ClientId = "unconfigured";
        target.Authority = Unconfigured;
        ApplySettings(target, working: !isTest);
    }

    private void ApplySettings(OpenIdConnectOptions target, bool working)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = db.CompanySignInSettings.AsNoTracking().FirstOrDefault(x => x.IsWorking == working);
            if (row is null || !CompanySettingsRules.TryParseProvider(row.Provider, out var provider)) return;
            var protector = scope.ServiceProvider.GetRequiredService<CompanySecretProtector>();
            target.ClientId = row.ClientId;
            target.ClientSecret = protector.Unprotect(row.ProtectedClientSecret);
            target.Authority = Authority(provider, row.TenantOrDomain);
        }
        catch (Exception)
        {
            target.Authority = Unconfigured;
        }
    }

    private string Authority(CompanyProvider provider, string tenantOrDomain) =>
        provider == CompanyProvider.Microsoft
            ? options.Value.MicrosoftAuthority.Replace("{tenant}", Uri.EscapeDataString(tenantOrDomain))
            : options.Value.GoogleAuthority;
}
