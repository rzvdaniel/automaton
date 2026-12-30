using System.Security.Cryptography;
using System.Text.Json;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.ServerBackup;

public sealed record BackupStorageInput(string Endpoint, string Bucket, string Region, string AccessKey, string? SecretKey, int Keep);

/// <summary>What the owner may read back: never a key or a password.</summary>
public sealed record BackupStorageSummary(bool Configured, string? Endpoint, string? Bucket, string? Region, bool AccessKeySet, bool SecretKeySet, int Keep);

public sealed record RunnerBackupResult(Guid RunnerId, string RunnerName, DateTime StartedAtUtc, DateTime FinishedAtUtc, string Outcome,
    string Where, int Apps, long BytesAdded, int Seconds, IReadOnlyList<string> Errors, string? Destination = null, bool OffSite = false);

public sealed record ServerArchiveResult(DateTime FinishedAtUtc, string Outcome, string? Archive, string? Message, string? Destination = null, bool OffSite = false);

public sealed record RestoreDrillResult(Guid RunnerId, string RunnerName, DateTime FinishedAtUtc, string Outcome, int AppsInRepository, int AppsRestored, int FilesRestored, int Seconds, string? Error);

public sealed record UnreportedMachine(Guid RunnerId, string RunnerName);

public sealed record BackupResults(IReadOnlyList<RunnerBackupResult> Runners, ServerArchiveResult? Server, IReadOnlyList<UnreportedMachine> Unreported);

public sealed record RemovedRunnerRepository(Guid RunnerId, string RunnerName, DateTime LastBackupAtUtc, int Apps, bool OffSite);

public sealed class BackupStorageUnreadableException : Exception
{
    public BackupStorageUnreadableException() : base("Saved backup storage settings cannot be decrypted. Restore the matching Data Protection key ring and database backup.") { }
}

/// <summary>
/// Backup storage, one repository password per Runner and the latest results, kept in the server database so the server
/// backup carries them. Storage and passwords are encrypted with the server's data protection keys.
/// </summary>
public sealed class BackupStorageSettings(ApplicationDbContext db, IDataProtectionProvider protection)
{
    public const int DefaultKeep = 14;
    private const string StorageKey = "Backup.Storage";
    private const string PasswordPrefix = "Backup.RunnerPassword.";
    private const string ResultPrefix = "Backup.Result.";
    private const string ServerResultKey = "Backup.Result.server";
    private const string LastCopyKey = "Backup.LastOffsiteCopy";
    private const string DrillPrefix = "Backup.Drill.";
    private const string SeenKey = "Backup.LastSeenAttempt";
    private const string AllowedKey = "Backup.AllowedRunners";
    private const string FolderKey = "Backup.ServerFolder";
    private readonly IDataProtector protector = protection.CreateProtector("Automaton.Backup.Storage", "v1");

    private sealed record LastCopy(DateTime AtUtc, string Destination);

    private sealed record StoredStorage(string Endpoint, string Bucket, string Region, string AccessKey, string SecretKey, int Keep);

    public async Task<BackupStorageSummary> GetSummaryAsync(CancellationToken token)
    {
        var stored = await ReadAsync(token);
        return stored is null
            ? new(false, null, null, null, false, false, DefaultKeep)
            : new(true, stored.Endpoint, stored.Bucket, stored.Region, stored.AccessKey.Length > 0, stored.SecretKey.Length > 0, stored.Keep);
    }

    public async Task<(BackupStorageAccess Access, int Keep)?> GetAccessAsync(CancellationToken token)
        => await ReadAsync(token) is { } stored
            ? (new BackupStorageAccess(stored.Endpoint, stored.Bucket, stored.Region, stored.AccessKey, stored.SecretKey), stored.Keep)
            : null;

    public async Task<string> ServerFolderAsync(CancellationToken token)
    {
        var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == FolderKey, token);
        if (row is not null) return row.Value;
        var folder = "server-" + Guid.NewGuid().ToString("N");
        await UpsertAsync(FolderKey, folder, "Folder of this server's archives in the shared backup storage.", token);
        return folder;
    }

    public async Task<IReadOnlySet<Guid>> GetAllowedRunnersAsync(CancellationToken token)
    {
        var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == AllowedKey, token);
        return row is null ? new HashSet<Guid>() : JsonSerializer.Deserialize<HashSet<Guid>>(row.Value)!;
    }

    public async Task SetRunnerAllowedAsync(Guid runnerId, bool allowed, CancellationToken token)
    {
        var set = new HashSet<Guid>(await GetAllowedRunnersAsync(token));
        if (allowed) set.Add(runnerId); else set.Remove(runnerId);
        await UpsertAsync(AllowedKey, JsonSerializer.Serialize(set), "Runners an administrator allowed to receive the backup storage access.", token);
    }

    public async Task<bool> MayReceiveStorageAsync(Guid runnerId, CancellationToken token)
    {
        if ((await GetAllowedRunnersAsync(token)).Contains(runnerId)) return true;
        return await db.RunnerUsers.AnyAsync(link => link.RunnerId == runnerId && db.UserRoles.Any(member => member.UserId == link.UserId
            && db.Roles.Any(role => role.Id == member.RoleId && role.Name == Enums.UserRole.SystemAdministrator)), token);
    }

    public async Task SaveAsync(BackupStorageInput input, CancellationToken token)
    {
        var current = await ReadAsync(token);
        if (string.IsNullOrWhiteSpace(input.AccessKey) && !string.IsNullOrEmpty(current?.AccessKey)) input = input with { AccessKey = current.AccessKey };
        Validate(input);
        var secret = string.IsNullOrEmpty(input.SecretKey) ? current?.SecretKey : input.SecretKey;
        if (string.IsNullOrEmpty(secret)) throw new ArgumentException("Enter the secret key when you first save the storage.");
        var stored = new StoredStorage(input.Endpoint.Trim().TrimEnd('/'), input.Bucket.Trim(), input.Region.Trim(), input.AccessKey.Trim(), secret, input.Keep);
        await UpsertAsync(StorageKey, protector.Protect(JsonSerializer.Serialize(stored)), "Encrypted backup storage settings.", token);
    }

    public async Task<string> PasswordForAsync(Guid runnerId, CancellationToken token)
    {
        var key = PasswordPrefix + runnerId.ToString("N");
        var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == key, token);
        if (row is not null) return Unprotect(row.Value);
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await UpsertAsync(key, protector.Protect(password), "Encrypted backup repository password of one Runner.", token);
        return password;
    }

    public async Task SaveResultAsync(RunnerBackupResult result, CancellationToken token)
    {
        await UpsertAsync(ResultPrefix + result.RunnerId.ToString("N"), JsonSerializer.Serialize(result), "Latest backup result of one Runner.", token);
        await RememberCopyAsync(result.Destination, result.FinishedAtUtc, token);
    }

    private async Task RememberCopyAsync(string? destination, DateTime at, CancellationToken token)
    {
        if (destination is not null)
            await UpsertAsync(LastCopyKey, JsonSerializer.Serialize(new LastCopy(at, destination)), "Last copy that reached the backup storage; a later failure does not change it.", token);
    }

    /// <summary>The last copy that reached the current storage, or else when that storage was last saved. Null without storage.</summary>
    public async Task<(DateTime AtUtc, bool Copied)?> LastCopyOrStorageSavedAsync(CancellationToken token)
    {
        if (await GetAccessAsync(token) is not { } storage) return null;
        var rows = await db.Settings.AsNoTracking().Where(item => item.Key == LastCopyKey || item.Key == StorageKey).ToDictionaryAsync(item => item.Key, token);
        var last = rows.TryGetValue(LastCopyKey, out var row) ? JsonSerializer.Deserialize<LastCopy>(row.Value) : null;
        return last?.Destination == DestinationOf(storage.Access) ? (last.AtUtc, true) : (rows[StorageKey].UpdatedAt, false);
    }

    public async Task SaveDrillAsync(RestoreDrillResult result, CancellationToken token)
        => await UpsertAsync(DrillPrefix + result.RunnerId.ToString("N"), JsonSerializer.Serialize(result), "Latest restore drill result of one Runner.", token);

    public async Task<IReadOnlyList<RestoreDrillResult>> GetDrillsAsync(CancellationToken token)
    {
        var rows = await db.Settings.AsNoTracking().Where(item => item.Key.StartsWith(DrillPrefix)).ToListAsync(token);
        var stored = rows.Select(row => JsonSerializer.Deserialize<RestoreDrillResult>(row.Value)!).ToDictionary(item => item.RunnerId);
        var machines = await BackedUpMachines().Select(item => new UnreportedMachine(item.Id, item.Name)).ToListAsync(token);
        return machines.Where(machine => stored.ContainsKey(machine.RunnerId)).Select(machine => stored[machine.RunnerId] with { RunnerName = machine.RunnerName })
            .OrderBy(item => item.RunnerName).ToList();
    }

    public async Task SaveServerResultAsync(ServerArchiveResult result, CancellationToken token)
    {
        await UpsertAsync(ServerResultKey, JsonSerializer.Serialize(result), "Latest backup result of the server's own archive.", token);
        await RememberCopyAsync(result.Destination, result.FinishedAtUtc, token);
    }

    public IQueryable<Runner> BackedUpMachines() => db.Runners.AsNoTracking()
        .Where(item => item.ApplicationProfile == RunnerApplicationProfiles.MachineManagement && item.DeletionRequestedAtUtc == null
            && item.InstallationId != null && item.InstallationId != "");

    public static string DestinationOf(BackupStorageAccess access) => access.Endpoint + "/" + access.Bucket;

    public async Task<IReadOnlyList<RemovedRunnerRepository>> GetRemovedRepositoriesAsync(CancellationToken token)
    {
        var current = await GetAccessAsync(token) is { } storage ? DestinationOf(storage.Access) : null;
        var rows = await db.Settings.AsNoTracking().Where(item => item.Key.StartsWith(ResultPrefix) && item.Key != ServerResultKey).ToListAsync(token);
        var stored = rows.Select(row => JsonSerializer.Deserialize<RunnerBackupResult>(row.Value)!).ToList();
        var ids = stored.Select(result => result.RunnerId).ToList();
        var present = await db.Runners.AsNoTracking().Where(item => ids.Contains(item.Id)).Select(item => item.Id).ToListAsync(token);
        return stored.Where(result => !present.Contains(result.RunnerId))
            .Select(result => new RemovedRunnerRepository(result.RunnerId, result.RunnerName, result.FinishedAtUtc, result.Apps, current is not null && result.Destination == current))
            .OrderByDescending(item => item.LastBackupAtUtc).ToList();
    }

    public async Task<BackupResults> GetResultsAsync(CancellationToken token)
    {
        var current = await GetAccessAsync(token) is { } storage ? DestinationOf(storage.Access) : null;
        bool IsThere(string? destination) => current is not null && destination == current;
        var rows = await db.Settings.AsNoTracking().Where(item => item.Key.StartsWith(ResultPrefix)).ToListAsync(token);
        var machines = await BackedUpMachines().Select(item => new UnreportedMachine(item.Id, item.Name)).ToListAsync(token);
        var stored = rows.Where(row => row.Key != ServerResultKey).Select(row => JsonSerializer.Deserialize<RunnerBackupResult>(row.Value)!)
            .ToDictionary(result => result.RunnerId);
        var runners = machines.Where(machine => stored.ContainsKey(machine.RunnerId))
            .Select(machine => stored[machine.RunnerId] with { RunnerName = machine.RunnerName, OffSite = IsThere(stored[machine.RunnerId].Destination), Destination = null })
            .OrderBy(result => result.RunnerName).ToList();
        var unreported = machines.Where(machine => !stored.ContainsKey(machine.RunnerId)).OrderBy(machine => machine.RunnerName).ToList();
        var server = rows.SingleOrDefault(row => row.Key == ServerResultKey);
        var archive = server is null ? null : JsonSerializer.Deserialize<ServerArchiveResult>(server.Value)!;
        return new(runners, archive is null ? null : archive with { OffSite = IsThere(archive.Destination), Destination = null }, unreported);
    }

    public async Task<string?> GetLastSeenAttemptAsync(CancellationToken token)
        => (await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == SeenKey, token))?.Value;

    public Task SetLastSeenAttemptAsync(string value, CancellationToken token)
        => UpsertAsync(SeenKey, value, "The host backup attempt the server last started Runner backups for.", token);

    private async Task<StoredStorage?> ReadAsync(CancellationToken token)
    {
        var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(item => item.Key == StorageKey, token);
        return row is null ? null : JsonSerializer.Deserialize<StoredStorage>(Unprotect(row.Value));
    }

    private string Unprotect(string value)
    {
        try { return protector.Unprotect(value); }
        catch (CryptographicException) { throw new BackupStorageUnreadableException(); }
    }

    private async Task UpsertAsync(string key, string value, string description, CancellationToken token)
    {
        var row = await db.Settings.SingleOrDefaultAsync(item => item.Key == key, token);
        if (row is null) db.Settings.Add(new Setting { Key = key, Value = value, Description = description });
        else { row.Value = value; row.UpdatedAt = DateTime.UtcNow; }
        await db.SaveChangesAsync(token);
    }

    private static void Validate(BackupStorageInput input)
    {
        if (!Uri.TryCreate(input.Endpoint?.Trim(), UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length > 0 || endpoint.PathAndQuery.Trim('/').Length > 0)
            throw new ArgumentException("The endpoint must be an https address such as https://<account>.r2.cloudflarestorage.com, without a user name or password.");
        if (string.IsNullOrWhiteSpace(input.Bucket) || input.Bucket.Contains('/')) throw new ArgumentException("Enter the bucket name.");
        if (string.IsNullOrWhiteSpace(input.Region)) throw new ArgumentException("Enter the region (auto for R2).");
        if (string.IsNullOrWhiteSpace(input.AccessKey)) throw new ArgumentException("Enter the access key.");
        if (input.Keep is < 1 or > 365) throw new ArgumentException("Keep between 1 and 365 backups.");
    }
}
