using Automaton.Api.Services.CompanySignIn;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Extensions;

public static class CompanySignInRegistration
{
    public static IServiceCollection AddCompanySignIn(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<CompanySignInOptions>(configuration.GetSection(CompanySignInOptions.SectionName));
        services.AddSingleton<CompanySecretProtector>();
        services.AddSingleton<CompanyTestTicket>();
        services.AddSingleton<CompanyLinkTicket>();
        services.AddScoped<CompanySettingsStore>();
        services.AddScoped<CompanyAccountLinker>();
        services.AddScoped<CompanyTickets>();
        services.AddScoped<CompanyPasswordPolicy>();
        services.AddScoped<CompanyLinkAdministration>();
        services.AddScoped<CompanySessionGuard>();
        services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>, CompanyOpenIdConnectConfigurator>();
        services.AddAuthentication()
            .AddOpenIdConnect(CompanySignInPaths.TestScheme, _ => { })
            .AddOpenIdConnect(CompanySignInPaths.LoginScheme, _ => { });
        return services;
    }

    public static IApplicationBuilder UseCompanySignInGate(this IApplicationBuilder app) =>
        app.UseMiddleware<CompanyGateMiddleware>();
}
