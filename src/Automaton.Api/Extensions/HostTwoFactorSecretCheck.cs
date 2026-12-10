using Automaton.Identity.TwoFactor;

namespace Automaton.Api.Extensions;

internal static class HostTwoFactorSecretCheck
{
    internal const string Command = "check-two-factor-secrets";

    internal static bool TryParse(string[] args) => args.Length > 0 && args[0] == Command;

    internal static async Task<int> RunAsync(IServiceProvider services, TextWriter output, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var count = await scope.ServiceProvider.GetRequiredService<TwoFactorSecretCheck>().CountAsync(cancellationToken);
            await output.WriteLineAsync($"two-factor secrets readable: {count.Readable} of {count.Total}");
            return count.Readable == count.Total ? 0 : 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await output.WriteLineAsync($"Check failed: {ex.GetType().Name}.");
            return 1;
        }
    }
}
