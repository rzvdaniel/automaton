using System.Text.Json;
using Automaton.Api.Data;
using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Home;

/// <summary>After a restore of the whole server, lists the approved connections that came back with the database: one of them may have been removed after the backup.</summary>
public static class RestoredConnections
{
    private sealed record RestoredFile(string? Backup, DateTimeOffset? RestoredAt);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static async Task<List<HomeCard>> CardsAsync(ApplicationDbContext db, IConfiguration configuration, CancellationToken token)
    {
        if ((await ReadAsync(configuration, token))?.RestoredAt is not { } restoredAt) return [];
        var rows = await db.AppConnections.AsNoTracking()
            .Where(row => row.DecidedAtUtc != null && row.DecidedAtUtc < restoredAt.UtcDateTime)
            .Join(db.WebApps.Where(app => app.DeletionClaimId == null), row => row.AppId, app => app.Id, (row, app) => new { Row = row, App = app.Name })
            .Join(db.WebApps.Where(app => app.DeletionClaimId == null), item => item.Row.ProviderAppId, app => app.Id, (item, app) => new { item.Row, item.App, Provider = app.Name })
            .OrderBy(item => item.App).ToListAsync(token);
        return rows.Where(item => item.Row.ApprovedRules.Count > 0).Select(item =>
            new HomeCard($"{HomeCardKeys.RestoredConnectionPrefix}{item.Row.Id:N}:{restoredAt.ToUnixTimeSeconds()}", HomeCardKeys.RestoredConnection, "warn",
                $"Restored: {PlainText.Clean(item.App, 80)} can use {PlainText.Clean(item.Provider, 80)}",
                "The restored backup held this approval. Remove it if it was removed after the backup, or dismiss this to keep it.",
                "Review", HomeNeedsYouService.ConnectionsPath(item.Row.ProviderAppId), true, item.Row.ProviderAppId)).ToList();
    }

    private static async Task<RestoredFile?> ReadAsync(IConfiguration configuration, CancellationToken token)
    {
        var path = Path.Combine(configuration["Installation:StatusDirectory"] ?? InstallationBackups.DefaultStatusDirectory, "restored.json");
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<RestoredFile>(stream, JsonOptions, token);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }
}
