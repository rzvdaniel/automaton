using Automaton.Identity.TwoFactor;
using Microsoft.AspNetCore.DataProtection;

namespace Automaton.Api.Services;

public sealed class TwoFactorSecretProtector(IDataProtectionProvider provider) : ITwoFactorSecretProtector
{
    private readonly IDataProtector protector = provider.CreateProtector("Automaton.TwoFactor.Secret");

    public string Protect(string plainText) => protector.Protect(plainText);

    public string Unprotect(string protectedText) => protector.Unprotect(protectedText);
}
