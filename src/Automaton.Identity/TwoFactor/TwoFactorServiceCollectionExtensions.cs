using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Automaton.Identity.TwoFactor;

public static class TwoFactorServiceCollectionExtensions
{
    public static IServiceCollection AddAutomatonTwoFactor(this IServiceCollection services, Action<TwoFactorOptions>? configure = null)
    {
        var options = new TwoFactorOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddScoped<LoginChallenges>();
        services.AddScoped<SecondFactorVerifier>();
        services.AddScoped<TwoFactorEnrolment>();
        services.AddScoped<TwoFactorReset>();
        services.AddScoped<TwoFactorSecretCheck>();
        return services;
    }
}
