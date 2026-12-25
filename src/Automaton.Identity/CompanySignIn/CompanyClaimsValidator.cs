namespace Automaton.Identity.CompanySignIn;

public static class CompanyClaimsValidator
{
    public static CompanyIdentityResult Validate(CompanyServerSettings settings, IReadOnlyDictionary<string, string> claims)
    {
        return settings.Provider == CompanyProvider.Microsoft
            ? ValidateMicrosoft(settings, claims)
            : ValidateGoogle(settings, claims);
    }

    private static CompanyIdentityResult ValidateMicrosoft(CompanyServerSettings settings, IReadOnlyDictionary<string, string> claims)
    {
        if (!claims.TryGetValue("tid", out var tenant) || !claims.TryGetValue("oid", out var oid) || string.IsNullOrEmpty(oid))
            return Refuse(CompanyRefusal.MissingIdentity);
        if (!string.Equals(tenant, settings.TenantOrDomain, StringComparison.OrdinalIgnoreCase))
            return Refuse(CompanyRefusal.OtherTenant);
        if (!claims.TryGetValue("acct", out var account) || account != "0")
            return Refuse(CompanyRefusal.Guest);

        var verified = claims.TryGetValue("xms_edov", out var edov) && IsTrue(edov);
        return Accept(CompanyProvider.Microsoft, $"{tenant}:{oid}", tenant, verified ? Email(claims) : null);
    }

    private static CompanyIdentityResult ValidateGoogle(CompanyServerSettings settings, IReadOnlyDictionary<string, string> claims)
    {
        if (!claims.TryGetValue("sub", out var subject) || string.IsNullOrEmpty(subject))
            return Refuse(CompanyRefusal.MissingIdentity);
        if (!claims.TryGetValue("hd", out var domain) || !string.Equals(domain, settings.TenantOrDomain, StringComparison.OrdinalIgnoreCase))
            return Refuse(CompanyRefusal.OtherTenant);

        var verified = claims.TryGetValue("email_verified", out var flag) && IsTrue(flag);
        return Accept(CompanyProvider.Google, subject, domain, verified ? Email(claims) : null);
    }

    private static CompanyIdentityResult Accept(CompanyProvider provider, string providerUserId, string tenant, string? verifiedEmail) =>
        new(CompanyRefusal.None, new CompanyIdentity(provider, providerUserId, tenant, verifiedEmail));

    private static CompanyIdentityResult Refuse(CompanyRefusal reason) => new(reason, null);

    private static string? Email(IReadOnlyDictionary<string, string> claims) =>
        claims.TryGetValue("email", out var email) && !string.IsNullOrWhiteSpace(email) ? email : null;

    private static bool IsTrue(string value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
}
