using Microsoft.AspNetCore.DataProtection;

namespace Automaton.Api.Services.CompanySignIn;

public sealed record CompanyTestTicketContent(Guid UserId, Guid SettingsId, long UpdatedAtTicks);

public sealed class CompanyTestTicket(IDataProtectionProvider provider)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly ITimeLimitedDataProtector protector =
        provider.CreateProtector("Automaton.CompanySignIn.TestTicket").ToTimeLimitedDataProtector();

    public string Issue(CompanyTestTicketContent content) =>
        protector.Protect($"{content.UserId:N}|{content.SettingsId:N}|{content.UpdatedAtTicks}", Lifetime);

    public CompanyTestTicketContent? Read(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        try
        {
            var parts = protector.Unprotect(ticket).Split('|');
            return parts.Length == 3 && Guid.TryParseExact(parts[0], "N", out var user)
                && Guid.TryParseExact(parts[1], "N", out var settings) && long.TryParse(parts[2], out var ticks)
                ? new CompanyTestTicketContent(user, settings, ticks)
                : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
