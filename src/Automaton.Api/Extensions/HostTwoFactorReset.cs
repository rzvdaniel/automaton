using Automaton.Api.Entities;
using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.Identity;

namespace Automaton.Api.Extensions;

internal static class HostTwoFactorReset
{
    internal const string Command = "reset-two-factor";

    internal static bool TryParse(string[] args, out string email)
    {
        email = args.Length == 2 && args[0] == Command ? args[1] : string.Empty;
        return args.Length > 0 && args[0] == Command;
    }

    internal static async Task<int> RunAsync(IServiceProvider services, string email, TextWriter output, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            await output.WriteLineAsync("Usage: reset-two-factor <email>");
            return 2;
        }

        try
        {
            await using var scope = services.CreateAsyncScope();
            var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(email);
            if (user is null)
            {
                await output.WriteLineAsync("No user with that email.");
                return 1;
            }

            await scope.ServiceProvider.GetRequiredService<TwoFactorReset>().ResetAsync(user.Id, null, null, cancellationToken);
            await output.WriteLineAsync($"Two-factor sign-in reset for {email}. They can sign in with the password alone.");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await output.WriteLineAsync($"Reset failed: {ex.GetType().Name}.");
            return 1;
        }
    }
}
