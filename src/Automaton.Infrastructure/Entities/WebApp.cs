using System.ComponentModel.DataAnnotations;
using Automaton.Api.Enums;
using Automaton.Core.Models;

namespace Automaton.Api.Entities;

public class WebApp
{
    public Guid Id { get; set; }
    /// <summary>Durable owner of whole-app deletion; admission stays closed until released or deleted.</summary>
    [ConcurrencyCheck]
    public Guid? DeletionClaimId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Definition { get; set; } = string.Empty;

    /// <summary>
    /// Serialized stack-neutral build, runtime, health, and storage contract.
    /// </summary>
    public string ApplicationContractJson { get; set; } =
        ApplicationContractSerialization.Serialize(ApplicationContractDefaults.Create());
    
    /// <summary>Paths this app ever offered as sensitive, so leaving out the mark or renaming the offer changes nothing.</summary>
    public List<string> SensitiveOfferPaths { get; set; } = [];

    /// <summary>The app is paused: its runtime is stopped, its schedules are off and its address answers "paused". Data, secrets and settings are kept.</summary>
    public bool IsPaused { get; set; }
    public DateTime? PausedAt { get; set; }
    /// <summary>Why the app was paused, as the person who paused it wrote it; cleared on resume. Shown to people who can open the app in Studio, never on the public paused page.</summary>
    public string? PausedReason { get; set; }

    // Publishing fields
    public bool IsPublished { get; set; }

    /// <summary>Any signed-in person on this server may open the app (not the public internet).</summary>
    public bool SharedWithServer { get; set; }

    /// <summary>Members of this team (project) may open the app after signing in; they cannot manage it.</summary>
    public Guid? SharedWithProjectId { get; set; }
    public bool IsForkable { get; set; } = false;
    public string? PublicUrl { get; set; }
    public DateTime? PublishedAt { get; set; }
    public int Version { get; set; } = 1;

    /// <summary>Controls whether the app runtime is reachable outside Studio.</summary>
    public string RuntimeVisibility { get; set; } = AppRuntimeVisibilities.Private;

    /// <summary>Controls whether the app appears in the public marketplace.</summary>
    public string CatalogVisibility { get; set; } = AppCatalogVisibilities.Unlisted;

    /// <summary>Controls whether the marketplace can offer a live runtime launch.</summary>
    public string MarketplacePreviewMode { get; set; } = MarketplacePreviewModes.Launchable;

    // Access control (future use)
    public bool RequiresAuthentication { get; set; } = false;
    public string? AllowedRoles { get; set; }
    
    // Project/Organization access control
    /// <summary>
    /// The access scope for this app (Personal, Project, or Public)
    /// </summary>
    public AccessScope Scope { get; set; } = AccessScope.Personal;
    
    /// <summary>
    /// If Scope is Project, this is the project the app belongs to
    /// </summary>
    public Guid? ProjectId { get; set; }

    // Analytics
    public int ViewCount { get; set; } = 0;
    public int StarCount { get; set; } = 0;
    public DateTime? LastViewedAt { get; set; }

    // Sample/Featured flags (admin-managed)
    public bool IsSample { get; set; } = false;
    public bool IsFeatured { get; set; } = false;

    // Creator-managed profile display
    public bool IsProfileFeatured { get; set; } = false;

    // Public profile display
    /// <summary>
    /// URL to app thumbnail image for card display
    /// </summary>
    public string? ThumbnailUrl { get; set; }

    /// <summary>
    /// App category for organization (e.g., "Business", "Productivity", "Entertainment")
    /// </summary>
    public string? Category { get; set; }

    /// <summary>
    /// Comma-separated tags for search/filtering
    /// </summary>
    public string? Tags { get; set; }

    /// <summary>
    /// Marketplace moderation status controlling whether the app is publicly discoverable.
    /// </summary>
    public string MarketplaceStatus { get; set; } = MarketplaceAppStatuses.Approved;

    /// <summary>
    /// Review workflow status used by admins to mark apps that need review.
    /// </summary>
    public string ReviewStatus { get; set; } = AppReviewStatuses.Approved;

    /// <summary>
    /// Public access status controlling whether the app is live, hidden, or disabled.
    /// </summary>
    public string AccessStatus { get; set; } = AppAccessStatuses.Active;

    /// <summary>
    /// Optional admin moderation reason shown in the admin review experience.
    /// </summary>
    public string? MarketplaceModerationReason { get; set; }

    public DateTime? MarketplaceModeratedAt { get; set; }
    public Guid? MarketplaceModeratedByUserId { get; set; }

    /// <summary>
    /// Original published app this app was forked from, if it was created through the remix flow.
    /// </summary>
    public Guid? ForkedFromAppId { get; set; }

    public Guid? ForkedFromAuthorUserId { get; set; }
    public string? ForkedFromAppName { get; set; }
    public string? ForkedFromAuthorName { get; set; }

    /// <summary>Catalog or Git source this app was installed from (owner/name), if any.</summary>
    public string? InstalledFromRepo { get; set; }

    /// <summary>Folder inside <see cref="InstalledFromRepo"/> the app came from; empty for the repository root.</summary>
    public string? InstalledFromFolder { get; set; }

    /// <summary>The pinned commit the app's files were fetched at.</summary>
    public string? InstalledFromCommit { get; set; }

    /// <summary>The branch updates follow ("HEAD": the default branch), or the commit itself for an app installed at an exact commit. Null: not recorded.</summary>
    public string? InstalledFromBranch { get; set; }

    /// <summary>The commit of <see cref="InstalledFromCommit"/> at the last successful deploy: what the app runs now. Null until a deploy succeeds after the install.</summary>
    public string? DeployedFromCommit { get; set; }

    /// <summary>The owner chose to keep their own version: the catalog offers no update until they resume (#1956).</summary>
    public bool CatalogUpdatesPaused { get; set; }

    /// <summary>
    /// Total tokens used in AI chat sessions for this app
    /// </summary>
    public int TotalChatTokensUsed { get; set; } = 0;

    /// <summary>
    /// Total number of prompts submitted in AI chat sessions for this app
    /// </summary>
    public int TotalPromptsSubmittedInChat { get; set; } = 0;

    /// <summary>
    /// Last time activity occurred in any chat session for this app
    /// </summary>
    public DateTime? LastChatActivityAt { get; set; }

    public DateTime Created { get; set; }
    public DateTime Updated { get; set; }

    // Navigation properties
    public virtual ICollection<WebAppUser> WebAppUsers { get; set; } = new List<WebAppUser>();
    public virtual ICollection<WebAppScreenshot> WebAppScreenshots { get; set; } = new List<WebAppScreenshot>();
    public virtual ICollection<ProjectApp> ProjectApps { get; set; } = new List<ProjectApp>();
    public virtual ICollection<AppDeploymentTarget> DeploymentTargets { get; set; } = new List<AppDeploymentTarget>();
}
