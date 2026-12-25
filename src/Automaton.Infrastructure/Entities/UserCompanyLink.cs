namespace Automaton.Api.Entities;

public class UserCompanyLink
{
    public Guid UserId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ProviderUserId { get; set; } = string.Empty;
    public string TenantOrDomain { get; set; } = string.Empty;
    public bool PasswordAllowed { get; set; }
    public DateTime LinkedAt { get; set; }
    public DateTime? LastCheckedAt { get; set; }
    public string? ProtectedProviderRefreshToken { get; set; }

    public const string UnlinkedPrefix = "unlinked:";

    public bool IsUnlinked => ProviderUserId.StartsWith(UnlinkedPrefix, StringComparison.Ordinal);

    public static string UnlinkedMarker(Guid userId) => UnlinkedPrefix + userId.ToString("N");
}
