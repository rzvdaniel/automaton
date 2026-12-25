using Microsoft.AspNetCore.DataProtection;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanySecretProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector protector = provider.CreateProtector("Automaton.CompanySignIn.Secret");

    public string Protect(string secret) => protector.Protect(secret);

    public string Unprotect(string protectedSecret) => protector.Unprotect(protectedSecret);
}
