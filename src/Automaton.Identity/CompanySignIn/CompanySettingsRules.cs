namespace Automaton.Identity.CompanySignIn;

public static class CompanySettingsRules
{
    private static readonly string[] GenericTenants = ["common", "organizations", "consumers"];

    public static bool TryParseProvider(string? value, out CompanyProvider provider) =>
        Enum.TryParse(value, ignoreCase: true, out provider) && Enum.IsDefined(provider);

    public static string? Check(CompanyProvider provider, string? tenantOrDomain, string? clientId, string? clientSecret)
    {
        var tenant = tenantOrDomain?.Trim();
        if (string.IsNullOrEmpty(tenant))
            return provider == CompanyProvider.Microsoft ? "The tenant is required." : "The domain is required.";
        if (GenericTenants.Contains(tenant, StringComparer.OrdinalIgnoreCase))
            return "Use your own tenant, not a generic one.";
        if (!IsSafeSegment(tenant))
            return provider == CompanyProvider.Microsoft ? "The tenant is not valid." : "The domain is not valid.";
        if (string.IsNullOrWhiteSpace(clientId)) return "The client ID is required.";
        if (string.IsNullOrWhiteSpace(clientSecret)) return "The client secret is required.";
        return null;
    }

    private static bool IsSafeSegment(string value) =>
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
}
