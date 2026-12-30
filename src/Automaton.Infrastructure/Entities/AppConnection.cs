using System.ComponentModel.DataAnnotations;

namespace Automaton.Api.Entities;

public sealed class AppConnection
{
    public Guid Id { get; set; }
    public Guid AppId { get; set; }
    [Required, MaxLength(60)]
    public string Name { get; set; } = string.Empty;
    public Guid ProviderAppId { get; set; }

    [MaxLength(60)]
    public string? Offer { get; set; }
    public List<string> ApprovedRules { get; set; } = [];
    public List<string> DeclinedRules { get; set; } = [];

    public bool ApprovedAsSensitive { get; set; }
    [MaxLength(200)]
    public string? ApprovedOwner { get; set; }
    [MaxLength(20)]
    public string? ApprovedAudience { get; set; }

    [MaxLength(64)]
    public string? TokenHash { get; set; }
    public string? ProtectedToken { get; set; }
    public DateTime? LastUsedAtUtc { get; set; }

    public Guid ChosenByUserId { get; set; }
    public Guid? DecidedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? DecidedAtUtc { get; set; }

    [ConcurrencyCheck]
    public Guid Revision { get; set; }
}
