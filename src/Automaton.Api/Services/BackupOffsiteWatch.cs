using Automaton.Api.Data;
using Automaton.Core.Models;
using Automaton.Api.Entities;
using Automaton.Api.ServerBackup;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed class BackupOffsiteWatch(ApplicationDbContext db, BackupStorageSettings settings, IBackupObjectStore store, TimeProvider time)
{
    public const string StaleEvent = "offsite-stale", VerifyEvent = "offsite-verify";
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(26);
    public static readonly TimeSpan VerifyEvery = TimeSpan.FromHours(6);
    private const string VerifiedKey = "BackupAlerts.OffsiteVerifiedAt", TriedKey = "BackupAlerts.OffsiteVerifyTriedAt";

    public async Task<DateTime?> VerifiedAtAsync(CancellationToken token)
        => DateTime.TryParse(await ReadAsync(VerifiedKey, token), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : null;

    public async Task<IReadOnlyList<BackupAlertObservation>> ObserveAsync(CancellationToken token)
    {
        if (await settings.GetAccessAsync(token) is not { } storage) return [];
        var results = await settings.GetResultsAsync(token);
        var copies = results.Runners.Where(run => run.OffSite && run.Outcome == BackupOutcomes.Succeeded).Select(run => run.FinishedAtUtc).ToList();
        if (results.Server is { OffSite: true, Outcome: BackupOutcomes.Succeeded } server) copies.Add(server.FinishedAtUtc);
        var observations = new List<BackupAlertObservation>();
        // A failed run replaces the result of a good one, so the last good copy is remembered on its own.
        if (await settings.LastCopyOrStorageSavedAsync(token) is { } last)
        {
            var copied = last.Copied || copies.Count > 0;
            copies.Add(last.AtUtc);
            if (!last.Copied && await VerifiedAtAsync(token) is { } verified) copies.Add(verified);
            var age = time.GetUtcNow().UtcDateTime - copies.Max();
            observations.Add(new(StaleEvent, "Off-site copy", age > StaleAfter ? true : copied ? false : null, $"no new off-site copy for {(int)age.TotalHours} hours", "Off-site copies are current again"));
        }
        if (await VerifyAsync(storage.Access, results.Server, token) is { } verify) observations.Add(verify);
        return observations;
    }

    private async Task<BackupAlertObservation?> VerifyAsync(BackupStorageAccess access, ServerArchiveResult? server, CancellationToken token)
    {
        if (server is not { OffSite: true, Outcome: BackupOutcomes.Succeeded, Archive: { } archive }) return null;
        var now = time.GetUtcNow().UtcDateTime;
        if (DateTime.TryParse(await ReadAsync(TriedKey, token), null, System.Globalization.DateTimeStyles.RoundtripKind, out var tried) && now - tried < VerifyEvery) return null;
        await WriteAsync(TriedKey, now.ToString("O"), token);
        try
        {
            var prefix = await settings.ServerFolderAsync(token) + "/";
            if (!(await store.ListAsync(access, prefix, token)).Contains(prefix + archive + ".tar.age"))
                return new(VerifyEvent, "Off-site check", true, "the latest server backup is missing from the storage", "Off-site copy is verified again");
            await WriteAsync(VerifiedKey, now.ToString("O"), token);
            return new(VerifyEvent, "Off-site check", false, null, "Off-site copy is verified again");
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or System.Xml.XmlException)
        {
            return new(VerifyEvent, "Off-site check", true, "the storage could not be read", "Off-site copy is verified again");
        }
    }

    private async Task<string?> ReadAsync(string key, CancellationToken token)
        => (await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == key, token))?.Value;

    private async Task WriteAsync(string key, string value, CancellationToken token)
    {
        var row = await db.Settings.SingleOrDefaultAsync(item => item.Key == key, token);
        if (row is null) db.Settings.Add(new Setting { Key = key, Value = value, Description = "Off-site backup alert timing." });
        else { row.Value = value; row.UpdatedAt = DateTime.UtcNow; }
        await db.SaveChangesAsync(token);
    }
}
