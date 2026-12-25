namespace Automaton.Identity.CompanySignIn;

public enum CompanyProvider
{
    Microsoft,
    Google
}

public enum CompanyRefusal
{
    None,
    OtherTenant,
    Guest,
    UnverifiedAddress,
    MissingIdentity
}

public sealed record CompanyServerSettings(CompanyProvider Provider, string TenantOrDomain);

public sealed record CompanyIdentity(CompanyProvider Provider, string ProviderUserId, string TenantOrDomain, string? Email);

public sealed record CompanyIdentityResult(CompanyRefusal Refusal, CompanyIdentity? Identity)
{
    public bool Accepted => Refusal == CompanyRefusal.None;
}
