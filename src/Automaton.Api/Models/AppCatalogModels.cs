using Automaton.Core.Models;

namespace Automaton.Api.Models;

/// <summary>One installable app in the catalog, as the Catalog tab shows it.</summary>
public sealed record CatalogEntryDto(
    string Id,
    string Name,
    string Summary,
    string Category,
    string Repo,
    string Folder,
    string Commit,
    string MinServerVersion,
    IReadOnlyList<string> Permissions,
    bool RequiresNewerServer,
    Guid? InstalledAppId,
    string SourceId,
    string SourceName,
    bool CustomSource,
    IReadOnlyList<string>? Tags = null,
    string? Icon = null,
    bool Recommended = false,
    int? RecommendedOrder = null,
    CatalogPublisherDto? Publisher = null,
    bool RequiresNewerRunner = false,
    IReadOnlyList<string>? Screenshots = null);

/// <summary>Who made a catalog app. Verified only for Automaton's own apps in the official catalog; the server decides, never the catalog file.</summary>
public sealed record CatalogPublisherDto(string Name, string? Logo, bool Verified);

/// <summary>A filter option with the number of apps behind it (over the whole catalog, not the current filters).</summary>
public sealed record CatalogFacet(string Value, string Label, int Count);

/// <summary>What the Catalog tab asks for. Filtering and paging happen on the server from the cached catalog.</summary>
public sealed class CatalogQuery
{
    public const int DefaultPageSize = 24;
    public const int MaximumPageSize = 100;

    /// <summary>Matches name, summary and tags, ignoring case.</summary>
    public string? Q { get; set; }
    public string? Category { get; set; }
    /// <summary>A catalog source id.</summary>
    public string? Source { get; set; }
    /// <summary>When true, only apps this user already installed.</summary>
    public bool Installed { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = DefaultPageSize;
}

/// <summary>One page of the catalog (Apps) plus where it came from: fresh, the last good copy (Stale), or nothing at all (Unavailable). Total is the number of apps matching the filters, TotalApps the whole catalog.</summary>
public sealed record CatalogResponse(
    IReadOnlyList<CatalogEntryDto> Apps,
    DateTime? FetchedAt,
    bool Stale,
    bool Unavailable,
    string? Message,
    int Total = 0,
    int TotalApps = 0,
    int Page = 1,
    int PageSize = CatalogQuery.DefaultPageSize,
    IReadOnlyList<CatalogFacet>? Categories = null,
    IReadOnlyList<CatalogFacet>? Sources = null);

/// <summary>A source pinned to one commit: repository (owner/name), folder inside it (empty for the root) and the commit.</summary>
public sealed record GitAppSource(string Repo, string Folder, string Commit, string? Branch = null);

/// <summary>What an install page needs to show before anything is created.</summary>
public sealed class CatalogInstallSourceModel
{
    public string Name { get; set; } = string.Empty;
    public string? Summary { get; set; }
    public string? Description { get; set; }
    public string Repo { get; set; } = string.Empty;
    public string Folder { get; set; } = string.Empty;
    public string Commit { get; set; } = string.Empty;
    public ApplicationContract? Application { get; set; }
    /// <summary>The app's docs/README.md at the pinned commit, or null when it ships none (or it is too large).</summary>
    public string? Readme { get; set; }
}

public sealed class CatalogInstallRequest
{
    public string Repo { get; set; } = string.Empty;
    public string? Folder { get; set; }
    public string Commit { get; set; } = string.Empty;
    public string? Name { get; set; }
    public Guid? RunnerId { get; set; }
    /// <summary>The branch updates follow ("HEAD": the default branch; a commit: none); also the one to install the newest commit of, when no commit is given.</summary>
    public string? Branch { get; set; }
    /// <summary>A read-only GitHub token for a private repository; stored as the app's secret GIT_ACCESS_TOKEN, never returned.</summary>
    public string? Token { get; set; }
    /// <summary>The name of a secret in the caller's own vault to read the token from, when no token is sent (the token itself stays on the server).</summary>
    public string? TokenSecret { get; set; }
}

public sealed class AppGitConnectRequest
{
    public string Repo { get; set; } = string.Empty;
    public string? Folder { get; set; }
    public string? Branch { get; set; }
    /// <summary>The name of a secret in the caller's own vault with a read-only token, for a private repository.</summary>
    public string? TokenSecret { get; set; }
    public bool ConfirmReplace { get; set; }
}

/// <summary>A catalog source as an administrator sees it. The token is never returned, only whether one is saved.</summary>
public sealed record CatalogSourceDto(string Id, string Name, string Repo, string Branch, bool Official, bool Enabled, bool HasToken, int? AppCount = null);

public sealed class CatalogSourceRequest
{
    public string Repo { get; set; } = string.Empty;
    public string? Branch { get; set; }
    public string? Name { get; set; }
    public string? Token { get; set; }
}

public sealed class CatalogSourceEnabledRequest
{
    public bool Enabled { get; set; }
}
