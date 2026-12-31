using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Automaton.Api.Constants;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Automaton.Api.Services;

public sealed class GitRepositoryNotFoundException(string message) : ArgumentException(message);

/// <summary>
/// Installs an app from a GitHub repository (public, or private with the owner's read-only token) at one pinned commit: a catalog entry or a pasted Git URL.
/// The files are fetched on the server (never on the browser), only from github.com, and written as the installing
/// user's own app; permissions are not granted here.
/// </summary>
public sealed partial class AppCatalogInstallService(
    ApplicationDbContext dbContext,
    UserContextService userContextService,
    AppFileStorageService fileStorageService,
    AppRunnerAssignmentPolicy runnerAssignmentPolicy,
    RecentActivityService recentActivityService,
    Services.Interfaces.IAuditEventService auditEventService,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    AppCatalogService catalog,
    AppSecretService? secrets = null) : IGitAppInstaller
{
    public const string TokenSecretName = "GIT_ACCESS_TOKEN";

    internal static readonly string TooLargeMessage =
        $"That repository's GitHub archive is larger than the {DeployPackageLimits.MaximumPackageBytes / 1024 / 1024} MiB limit. "
        + "Leave out files the app does not need by marking them export-ignore in .gitattributes.";
    public const string ClientName = "github-source";
    private const string NotFoundMessage = "GitHub could not find that repository, branch or commit: not found, or the token has no read access.";

    private Guid UserId => userContextService.GetUserId();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}$")]
    private static partial Regex RepoPattern();

    [GeneratedRegex(@"^[0-9a-f]{40}$")]
    private static partial Regex CommitPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$")]
    private static partial Regex FolderPattern();

    [GeneratedRegex(@"^https://github\.com/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?(?:/tree/([A-Za-z0-9_.-]+)(?:/(.+?))?)?/?$")]
    private static partial Regex GitUrlPattern();

    public static bool IsValidSource(string repo, string? folder, string commit) =>
        RepoPattern().IsMatch(repo)
        && CommitPattern().IsMatch(commit)
        && IsValidFolder(folder);

    internal static bool IsExactCommit(string? branch) => branch is not null && CommitPattern().IsMatch(branch);

    private static bool IsValidFolder(string? folder) =>
        string.IsNullOrEmpty(folder) || (folder.Length <= 300 && FolderPattern().IsMatch(folder) && !folder.Split('/').Any(part => part is "." or ".."));

    /// <summary>Turns a pasted https://github.com/owner/repo[/tree/ref[/folder]] URL into a pinned source.</summary>
    public async Task<GitAppSource> ResolveUrlAsync(string url, CancellationToken cancellationToken, string? token = null)
    {
        var match = GitUrlPattern().Match((url ?? "").Trim());
        if (!match.Success)
            throw new ArgumentException("Paste a GitHub repository address such as https://github.com/owner/name.");
        var repo = $"{match.Groups[1].Value}/{match.Groups[2].Value}";
        var folder = match.Groups[4].Success ? match.Groups[4].Value : "";
        if (!IsValidFolder(folder)) throw new ArgumentException("That folder name is not valid.");
        var reference = match.Groups[3].Success ? match.Groups[3].Value : "HEAD";
        var commit = await ResolveCommitAsync(repo, reference, token, cancellationToken);
        return new GitAppSource(repo, folder, commit, BranchToFollow(reference, commit));
    }

    /// <summary>The commit a branch, tag or HEAD points to now.</summary>
    public async Task<string> ResolveCommitAsync(string repo, string reference, string? token, CancellationToken cancellationToken)
    {
        if (!RepoPattern().IsMatch(repo ?? "")) throw new ArgumentException("The repository must be a GitHub owner/name.");
        using var response = await SendAsync(
            $"{Base("Catalog:ApiBaseUrl", "https://api.github.com")}/repos/{repo}/commits/{Uri.EscapeDataString(reference)}",
            "application/vnd.github.sha", token, HttpCompletionOption.ResponseContentRead, cancellationToken);
        RequireAnswer(response);
        var commit = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
        if (!CommitPattern().IsMatch(commit)) throw new ArgumentException("GitHub did not return a commit for that address.");
        return commit;
    }

    private static void RequireAnswer(HttpResponseMessage response)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new GitRepositoryNotFoundException(NotFoundMessage);
        if ((int)response.StatusCode is 403 or 429 or >= 500)
            throw new ArgumentException($"GitHub did not answer the question (status {(int)response.StatusCode}, perhaps its hourly limit, or a token without permission for this repository). Try again later, or check the token.");
        if (!response.IsSuccessStatusCode) throw new ArgumentException(NotFoundMessage);
    }

    public async Task<CatalogInstallSourceModel> GetSourceAsync(GitAppSource source, CancellationToken cancellationToken, string? token = null)
    {
        using var package = await DownloadAsync(source, cancellationToken, token);
        var manifest = ReadManifest(package, source);
        return new CatalogInstallSourceModel
        {
            Name = manifest.Name,
            Summary = manifest.Summary,
            Description = manifest.Description,
            Repo = source.Repo,
            Folder = source.Folder,
            Commit = source.Commit,
            Application = manifest.Application,
            Readme = await ReadReadmeAsync(package, source, cancellationToken)
        };
    }

    private const int MaxReadmeBytes = 256 * 1024;

    /// <summary>docs/README.md from the app's folder; null when missing or larger than 256 KB.</summary>
    internal static async Task<string?> ReadReadmeAsync(ZipArchive package, GitAppSource source, CancellationToken cancellationToken)
    {
        var file = AppFiles(package, source).FirstOrDefault(item => item.Path == "docs/README.md");
        if (file.Entry is null || file.Entry.Length > MaxReadmeBytes) return null;
        using var reader = new StreamReader(file.Entry.Open());
        return await reader.ReadToEndAsync(cancellationToken);
    }

    public async Task<AppModel> InstallAsync(CatalogInstallRequest request, CancellationToken cancellationToken)
    {
        var (source, token, package) = await ReadAsync(request, cancellationToken);
        using var _ = package;
        var manifest = ReadManifest(package, source);
        var name = string.IsNullOrWhiteSpace(request.Name) ? manifest.Name : request.Name.Trim();
        if (name.Length > 200) name = name[..200];

        var pinned = await catalog.PinnedAsync(source.Repo, source.Folder, cancellationToken);
        var category = pinned?.Category;
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var entity = new WebApp
        {
            Id = id,
            Name = name,
            Summary = manifest.Summary ?? string.Empty,
            Description = manifest.Description ?? string.Empty,
            Definition = "{}",
            ApplicationContractJson = ApplicationContractSerialization.Serialize(manifest.Application),
            Version = 1,
            Scope = AccessScope.Personal,
            Tags = AppTagNormalizer.Serialize((string?)null),
            ThumbnailUrl = pinned?.IconUrl,
            InstalledFromRepo = source.Repo,
            InstalledFromFolder = source.Folder,
            InstalledFromCommit = source.Commit,
            InstalledFromBranch = source.Branch,
            Category = string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
            Created = now,
            Updated = now
        };
        dbContext.WebApps.Add(entity);
        dbContext.WebAppUsers.Add(new WebAppUser { WebAppId = id, UserId = UserId });
        // No Runner named: use the default one, as Studio does, and refuse rather than leave an app that cannot run.
        var runnerId = request.RunnerId ?? await runnerAssignmentPolicy.FindDefaultRunnerIdAsync(UserId, cancellationToken)
            ?? throw new ArgumentException("No online Runner is available to run this app. Connect a Runner first, or name one with a Runner id. Nothing was installed.", nameof(request));
        try { await runnerAssignmentPolicy.AssignAsync(entity, runnerId, UserId); }
        catch (InvalidOperationException exception) { throw new ArgumentException(exception.Message, nameof(request), exception); }
        await dbContext.SaveChangesAsync(cancellationToken);

        try
        {
            await WriteSourceAsync(package, source, id, cancellationToken);
            if (token is not null) await secrets!.SetAsync(id, UserId, TokenSecretName, token, cancellationToken);
        }
        catch
        {
            // Do not leave an app without its files behind (it would also show as Installed in the catalog).
            try
            {
                dbContext.WebApps.Remove(entity);
                await dbContext.SaveChangesAsync(CancellationToken.None);
                await fileStorageService.DeleteAppAsync(UserId, id);
            }
            catch
            {
                // The install error below is the one to report.
            }
            throw;
        }
        await recentActivityService.LogAppActivityAsync(ActivityType.AppCreated, entity.Name, id);
        await auditEventService.WriteAsync(new AuditEventWriteRequest
        {
            Action = AuditActions.InstalledFromSource,
            EntityType = AuditEntityTypes.App,
            EntityId = id,
            EventType = AuditEventTypes.AppInstalledFromSource,
            Message = $"App '{entity.Name}' was installed from {source.Repo}",
            Outcome = AuditOutcomes.Success,
            ActorUserId = UserId,
            Metadata = new { source.Repo, source.Folder, source.Commit, NewAppId = id }
        });

        var saved = dbContext.WebApps.Local.First(app => app.Id == id);
        var model = AppsService.MapToModel(saved, null, UserId);
        AppsService.ApplyStorageMetadata(model, await fileStorageService.GetAppStorageMetadataAsync(UserId, id));
        return model;
    }

    /// <summary>The token is used, and saved with the app, only when GitHub does not find the repository without it, never after a rate limit or an outage.</summary>
    private async Task<(GitAppSource Source, string? Token, ZipArchive Package)> ReadAsync(CatalogInstallRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var (open, _) = await SourceAndTokenAsync(new() { Repo = request.Repo, Folder = request.Folder, Commit = request.Commit, Branch = request.Branch }, cancellationToken);
            return (open, null, await DownloadAsync(open, cancellationToken));
        }
        catch (GitRepositoryNotFoundException) when (!string.IsNullOrWhiteSpace(request.Token) || !string.IsNullOrWhiteSpace(request.TokenSecret))
        {
            var (source, token) = await SourceAndTokenAsync(request, cancellationToken);
            return (source, token, await DownloadAsync(source, cancellationToken, token));
        }
    }

    internal async Task<(GitAppSource Source, string? Token)> SourceAndTokenAsync(CatalogInstallRequest request, CancellationToken cancellationToken)
    {
        var token = string.IsNullOrWhiteSpace(request.Token) ? null : request.Token.Trim();
        token ??= await PersonalTokenAsync(request.TokenSecret, cancellationToken);
        if (token is not null && secrets is null) throw new InvalidOperationException("Secrets are not available.");
        var commit = request.Commit;
        if (string.IsNullOrWhiteSpace(commit) && !string.IsNullOrWhiteSpace(request.Branch))
            commit = await ResolveCommitAsync(request.Repo, request.Branch.Trim(), token, cancellationToken);
        return (Validated(request.Repo, request.Folder, commit) with { Branch = BranchToFollow(request.Branch, commit) }, token);
    }

    /// <summary>"HEAD" follows the default branch; an exact commit is kept as itself and follows nothing. Null: the install named neither, as from a catalog.</summary>
    internal static string? BranchToFollow(string? reference, string commit)
    {
        reference = reference?.Trim();
        if (string.IsNullOrEmpty(reference)) return null;
        if (reference.Length >= 7 && commit.StartsWith(reference, StringComparison.OrdinalIgnoreCase)) return commit;
        return reference.Length <= 255 ? reference : throw new ArgumentException("That branch name is too long.");
    }

    /// <summary>The token saved under this name in the caller's own vault; null when no name is given.</summary>
    public async Task<string?> PersonalTokenAsync(string? secretName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(secretName)) return null;
        var name = secretName.Trim();
        if (!ApplicationSecretNames.IsValidName(name)) throw new ArgumentException($"'{name}' is not a valid secret name.");
        return (secrets is null ? null : await secrets.ReadUserSecretAsync(UserId, name, cancellationToken))
            ?? throw new ArgumentException($"Your personal vault has no secret named {name}. Save the read-only token there first (Studio: Settings → Personal secrets, or automaton secrets set {name} --user).");
    }

    private static GitAppSource Validated(string repo, string? folder, string commit)
    {
        folder = (folder ?? "").Trim('/');
        if (!IsValidSource(repo ?? "", folder, commit ?? ""))
            throw new ArgumentException("The source must be a GitHub owner/name, an optional folder and a full 40-character commit.");
        return new GitAppSource(repo!, folder, commit!);
    }

    public static GitAppSource Validate(string repo, string? folder, string commit) => Validated(repo, folder, commit);

    internal async Task<ZipArchive> DownloadAsync(GitAppSource source, CancellationToken cancellationToken, string? token = null)
    {
        // A private catalog source's token is used only for an app its own catalog lists at exactly this folder and commit.
        token ??= await catalog.TokenForAsync(source.Repo, source.Folder, source.Commit, cancellationToken);
        var url = token is null
            ? $"{Base("Catalog:ArchiveBaseUrl", "https://codeload.github.com")}/{source.Repo}/zip/{source.Commit}"
            : $"{Base("Catalog:ApiBaseUrl", "https://api.github.com")}/repos/{source.Repo}/zipball/{source.Commit}";
        using var response = await SendAsync(url, null, token, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        RequireAnswer(response);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var file = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 128 * 1024,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows()) file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var buffer = new FileStream(Path.Combine(Path.GetTempPath(), $"automaton-git-{Guid.NewGuid():N}.zip"), file);
        try
        {
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > DeployPackageLimits.MaximumPackageBytes) throw new ArgumentException(TooLargeMessage);
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }
            buffer.Position = 0;
            var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
            AppArchiveStorageBounds.Validate(archive);
            return archive;
        }
        catch (Exception exception)
        {
            await buffer.DisposeAsync();
            if (exception is not InvalidDataException) throw;
            throw new ArgumentException("GitHub returned an archive that cannot be read: " + exception.Message);
        }
    }

    /// <summary>The files of the app, with the archive's top-level folder and the app folder removed.</summary>
    internal static IEnumerable<(ZipArchiveEntry Entry, string Path)> AppFiles(ZipArchive package, GitAppSource source)
    {
        var prefix = source.Folder.Length == 0 ? "" : source.Folder + "/";
        foreach (var entry in package.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var full = entry.FullName.Replace('\\', '/');
            var slash = full.IndexOf('/');
            if (slash < 0) continue;
            var inside = full[(slash + 1)..];
            if (!inside.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var relative = inside[prefix.Length..];
            if (relative.Length > 0) yield return (entry, relative);
        }
    }

    internal static Manifest ReadManifest(ZipArchive package, GitAppSource source)
    {
        var file = AppFiles(package, source).FirstOrDefault(item => item.Path == "automaton.json");
        if (file.Entry is null)
            throw new ArgumentException("That location has no automaton.json, so it is not an Automaton app.");
        try
        {
            using var reader = new StreamReader(file.Entry.Open());
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            var root = document.RootElement;
            var contract = root.TryGetProperty("application", out var application)
                ? ApplicationContractSerialization.Deserialize(application.GetRawText())
                : ApplicationContractDefaults.Create();
            string? Text(string property) => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var name = Text("name") ?? source.Folder.Split('/').Last();
            if (string.IsNullOrWhiteSpace(name)) name = source.Repo.Split('/').Last();
            return new Manifest(name, Text("summary"), Text("description") ?? string.Empty, contract);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new ArgumentException("The app's automaton.json is not valid: " + exception.Message);
        }
    }

    private async Task WriteSourceAsync(ZipArchive package, GitAppSource source, Guid appId, CancellationToken cancellationToken)
    {
        await fileStorageService.SaveAppAsync(UserId, appId, new AppDefinition { HtmlContent = null, Version = 1 });
        await fileStorageService.UpdateAppStorageMetadataAsync(UserId, appId, metadata =>
        {
            metadata.DevelopmentMode = AppDevelopmentModes.Studio;
            metadata.SourceAvailable = true;
            metadata.RuntimeSource = AppRuntimeSources.Studio;
        });

        await ExtractAsync(package, source, fileStorageService.GetAppSourceDirectoryPath(UserId, appId), cancellationToken);
    }

    /// <summary>Writes the app's files into the folder; files already there that the archive does not have are left alone.</summary>
    internal static async Task ExtractAsync(ZipArchive package, GitAppSource source, string directory, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(directory);
        var files = AppFiles(package, source).ToList();
        var notStored = NotStored(files);
        foreach (var (entry, relative) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (notStored(relative) && relative != ManifestFileName && relative != AutomatonIgnoreFileName)
                continue;
            var destination = Path.GetFullPath(Path.Combine(root, relative));
            if (!destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ArgumentException($"The archive entry '{relative}' is outside the app folder.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = entry.Open();
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await AppArchiveStorageBounds.CopyExactlyAsync(input, output, entry.Length, AppArchiveStorageBounds.MaximumExpandedBytes, cancellationToken);
        }
    }

    /// <summary>True for archive files left out of the stored source: AGENTS.md, CLAUDE.md and the app's .automatonignore entries; a later "!" line brings a file back.</summary>
    internal static Func<string, bool> NotStored(IEnumerable<(ZipArchiveEntry Entry, string Path)> files)
    {
        var rules = new List<(Matcher Matcher, bool Negation)>();
        Matcher Of(string pattern)
        {
            var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
            var line = pattern.StartsWith("./") ? pattern[2..] : pattern.TrimStart('/');
            var glob = line.EndsWith('/') ? line + "**" : line;
            matcher.AddInclude(glob);
            if (!line.Contains('/') || line.TrimEnd('/').IndexOf('/') < 0) matcher.AddInclude("**/" + glob);
            return matcher;
        }
        rules.Add((Of("AGENTS.md"), false));
        rules.Add((Of("CLAUDE.md"), false));
        var ignore = files.FirstOrDefault(file => file.Path == AutomatonIgnoreFileName).Entry;
        if (ignore is not null)
        {
            using var reader = new StreamReader(ignore.Open());
            foreach (var raw in reader.ReadToEnd().Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var negation = line[0] == '!';
                rules.Add((Of(negation ? line[1..].Trim() : line), negation));
            }
        }
        var neverStored = Of(".automaton/");
        return path =>
        {
            if (neverStored.Match(path).HasMatches) return true;
            var skipped = false;
            foreach (var (matcher, negation) in rules)
                if (matcher.Match(path).HasMatches) skipped = !negation;
            return skipped;
        };
    }

    private const string ManifestFileName = "automaton.json";
    private const string AutomatonIgnoreFileName = ".automatonignore";

    private const int MaxRedirects = 5;

    /// <summary>Sends a GET and follows redirects by hand: the token goes only to the two configured GitHub hosts, never to the host a redirect names.</summary>
    private async Task<HttpResponseMessage> SendAsync(string url, string? accept, string? token, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        var allowed = new[] { Base("Catalog:ApiBaseUrl", "https://api.github.com"), Base("Catalog:ArchiveBaseUrl", "https://codeload.github.com") }
            .Select(value => new Uri(value).Authority).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var client = Client();
        var current = new Uri(url);
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (accept is not null) request.Headers.TryAddWithoutValidation("Accept", accept);
            if (token is not null && allowed.Contains(current.Authority)) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
            var response = await client.SendAsync(request, completion, cancellationToken);
            var redirect = (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 ? response.Headers.Location : null;
            if (redirect is null) return response;
            response.Dispose();
            if (hop >= MaxRedirects) throw new ArgumentException("GitHub redirected too many times.");
            current = redirect.IsAbsoluteUri ? redirect : new Uri(current, redirect);
            if (current.Scheme != Uri.UriSchemeHttps && !allowed.Contains(current.Authority)) throw new ArgumentException("GitHub redirected to an address that is not allowed.");
        }
    }

    private HttpClient Client()
    {
        var client = httpClientFactory.CreateClient(ClientName);
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Automaton-Server");
        return client;
    }

    private string Base(string key, string fallback) => (configuration[key] is { Length: > 0 } value ? value : fallback).TrimEnd('/');

    internal sealed record Manifest(string Name, string? Summary, string? Description, ApplicationContract Application);
}
