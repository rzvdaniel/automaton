using Microsoft.AspNetCore.DataProtection;

namespace Automaton.Api.Services.CompanySignIn;

public sealed record CompanyLinkTicketContent(Guid UserId, Guid SessionId, string Binding);

public sealed class CompanyLinkTicket(IDataProtectionProvider provider)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly ITimeLimitedDataProtector protector =
        provider.CreateProtector("Automaton.CompanySignIn.LinkTicket").ToTimeLimitedDataProtector();

    public string Issue(CompanyLinkTicketContent content) => protector.Protect($"{content.UserId:N}|{content.SessionId:N}|{content.Binding}", Lifetime);

    public CompanyLinkTicketContent? Read(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return null;
        try
        {
            var parts = protector.Unprotect(ticket).Split('|');
            return parts.Length == 3 && parts[2].Length > 0 && Guid.TryParseExact(parts[0], "N", out var user) && Guid.TryParseExact(parts[1], "N", out var session)
                ? new CompanyLinkTicketContent(user, session, parts[2])
                : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
