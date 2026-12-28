using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace Automaton.Api.ServerHealth;

/// <summary>
/// Finds the newest stable server release the same way the update script does: the published releases that are not drafts or
/// pre-releases (a release that changed an infrastructure service stays a pre-release until the owner publishes it). The answer is cached for an hour; null means it could not be determined.
/// </summary>
public sealed partial class LatestReleaseClient(IHttpClientFactory httpClientFactory, IMemoryCache cache)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    public async Task<string?> GetLatestVersionAsync(CancellationToken token)
    {
        if (cache.TryGetValue(nameof(LatestReleaseClient), out string? cached)) return cached;
        string? latest = null;
        try { latest = await FetchAsync(token); }
        catch (Exception exception) when (exception is HttpRequestException or JsonException || exception is TaskCanceledException && !token.IsCancellationRequested)
        {
            // Unreachable registry: report "unknown" and retry sooner.
        }
        cache.Set(nameof(LatestReleaseClient), latest, latest is null ? TimeSpan.FromMinutes(5) : CacheFor);
        return latest;
    }

    private async Task<string?> FetchAsync(CancellationToken token)
    {
        using var client = httpClientFactory.CreateClient(nameof(LatestReleaseClient));
        client.Timeout = TimeSpan.FromSeconds(10);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("automaton-server");
        var tags = new List<string?>();
        for (var page = 1; page < 100; page++)
        {
            using var releases = JsonDocument.Parse(await client.GetStringAsync(
                $"https://api.github.com/repos/rzvdaniel/automaton/releases?per_page=100&page={page}", token));
            if (releases.RootElement.GetArrayLength() == 0) break;
            tags.AddRange(StableTags(releases.RootElement));
        }
        return NewestStable(tags);
    }

    public static IEnumerable<string?> StableTags(JsonElement releases)
        => releases.EnumerateArray()
            .Where(release => !release.GetProperty("draft").GetBoolean() && !release.GetProperty("prerelease").GetBoolean())
            .Select(release => release.GetProperty("tag_name").GetString());

    /// <summary>The highest <c>server-vX.Y.Z</c> tag in plain form (X.Y.Z).</summary>
    public static string? NewestStable(IEnumerable<string?> tags)
        => tags.Where(tag => tag is not null && StableTag().IsMatch(tag))
            .Select(tag => Version.Parse(tag!["server-v".Length..]))
            .OrderDescending().FirstOrDefault()?.ToString();

    [GeneratedRegex(@"^server-v\d+\.\d+\.\d+$")]
    private static partial Regex StableTag();
}
