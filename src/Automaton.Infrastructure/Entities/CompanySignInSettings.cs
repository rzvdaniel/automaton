namespace Automaton.Api.Entities;

public class CompanySignInSettings
{
    public Guid Id { get; set; }
    public bool IsWorking { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string TenantOrDomain { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ProtectedClientSecret { get; set; } = string.Empty;
    public bool RequireForEveryone { get; set; }
    public Guid? UpdatedByUserId { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastTestAt { get; set; }
    public bool? LastTestPassed { get; set; }
    public string? LastTestError { get; set; }
}
