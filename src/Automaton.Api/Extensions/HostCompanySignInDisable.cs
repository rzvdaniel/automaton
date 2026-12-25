using Automaton.Api.Services.CompanySignIn;
using Automaton.Api.Services.Interfaces;

namespace Automaton.Api.Extensions;

internal static class HostCompanySignInDisable
{
    internal const string Command = "disable-company-sign-in";

    internal static bool TryParse(string[] args) => args.Length > 0 && args[0] == Command;

    internal static async Task<int> RunAsync(IServiceProvider services, TextWriter output, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var turnedOff = await scope.ServiceProvider.GetRequiredService<CompanySettingsStore>().TurnOffAsync(cancellationToken);
            if (!turnedOff)
            {
                await output.WriteLineAsync("Company sign-in is already off.");
                return 0;
            }

            await scope.ServiceProvider.GetRequiredService<IAuditEventService>().WriteAsync(
                "CompanySignIn.TurnedOff", "CompanySignIn", null, "Company sign-in turned off from the host.", cancellationToken: cancellationToken);
            await output.WriteLineAsync("Company sign-in is off. Everyone can sign in with their password again.");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await output.WriteLineAsync($"Turning company sign-in off failed: {ex.GetType().Name}.");
            return 1;
        }
    }
}
