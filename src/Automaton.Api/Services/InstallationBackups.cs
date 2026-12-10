using System.Text.Json;
using System.Text.RegularExpressions;

namespace Automaton.Api.Services;

public sealed record InstallationBackup(string Name, DateTimeOffset CreatedAt, long SizeBytes, string RestoreCommand,
    long? ArchiveSizeBytes, string? ArchiveSha256, IReadOnlyList<InstallationBackupApp>? Apps = null, IReadOnlyList<string>? Warnings = null);

public sealed record RemoteBackupApp(string Id, string Name, string Runner);

public sealed record InstallationBackupApp(string Id, string Kind, long SizeBytes);

public sealed record AppRestoreStatus(string State, string? Backup, string? App, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? Error);

public sealed record InstallationBackupStatus(
    bool Available,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastSuccessAt,
    string? LastError,
    int Keep,
    string? Directory,
    string BackupNowCommand,
    string? BackupRecipient,
    string? BackupKeyCommand,  // set only while the private key is still on the server; null means it is kept off the server
    IReadOnlyList<InstallationBackup> Backups,
    DateTimeOffset? NextRunAt = null,
    bool TriggerAvailable = false,
    bool RequestPending = false,
    string? Hint = null,
    string? BackupKeyRemoveCommand = null,
    string? NightlyTime = null,
    AppRestoreStatus? AppRestore = null)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<RemoteBackupApp> RemoteApps { get; init; } = [];
}

public enum InstallationBackupRequestResult { Accepted, InProgress, TriggerMissing, TriggerBlocked }

public readonly record struct BackupSettingsRequest(int Keep, string Time);

/// <summary>
/// Reads the backup status that the host's backup.sh writes into the read-only installation status mount.
/// The API never runs backups or restores itself; restores are commands an operator runs on the server.
/// </summary>
public static partial class InstallationBackups
{
    public const string DefaultStatusDirectory = "/app/installation-status";
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(36);
    private const string InstallDirectory = "/opt/automaton-server";
    public const string DefaultBackupDirectory = "/app/installation-backups";
    public const string DefaultRequestsDirectory = "/app/backup-requests";

    public static async Task<InstallationBackupStatus> ReadAsync(IConfiguration configuration, CancellationToken token)
    {
        var status = await ReadStatusFileAsync(configuration, token);
        var requests = RequestsDirectory(configuration);
        var request = Path.Combine(requests, "request.json");
        var pending = File.Exists(request);
        var stalled = pending && DateTime.UtcNow - File.GetLastWriteTimeUtc(request) > InstallationUpdate.PickupTimeout;
        return status with
        {
            AppRestore = await ReadRestoreAsync(configuration, token),
            TriggerAvailable = Directory.Exists(requests),
            RequestPending = pending,
            Hint = stalled ? "The server has not picked up the backup request. On the server, run: sudo bash /opt/automaton-server/backup.sh --install-timer" : null
        };
    }

    /// <summary>
    /// Asks the host to take a backup now. Like server updates, the API never runs it: it drops a request file that a
    /// root systemd path unit (automaton-backup-request.path, installed by backup.sh) turns into the normal backup.
    /// </summary>
    public static async Task<InstallationBackupRequestResult> RequestAsync(
        IConfiguration configuration, string requestedBy, DateTimeOffset now, CancellationToken token)
    {
        var requests = RequestsDirectory(configuration);
        if (!Directory.Exists(requests)) return InstallationBackupRequestResult.TriggerMissing;
        var target = Path.Combine(requests, "request.json");
        if (Directory.Exists(target)) return InstallationBackupRequestResult.TriggerBlocked;
        if (File.Exists(target)) return InstallationBackupRequestResult.InProgress;
        var temporary = Path.Combine(requests, $".request-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
            {
                requestedBy = InstallationUpdate.SafeLabel(requestedBy), requestedAtUtc = now
            }), token);
            File.Move(temporary, target);
            return InstallationBackupRequestResult.Accepted;
        }
        catch (IOException) when (File.Exists(target)) { return InstallationBackupRequestResult.InProgress; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return InstallationBackupRequestResult.TriggerBlocked;
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static readonly TimeSpan RestoreStuckAfter = TimeSpan.FromHours(2);

    /// <summary>The backup must be listed in the status and the app must be one the backup holds data for; anything else is refused.</summary>
    public static bool HasAppData(InstallationBackupStatus status, string backup, string app)
        => status.Backups.Any(item => item.Name == backup && item.Apps is not null && item.Apps.Any(entry => entry.Id == app));

    public static bool IsRestoreRunning(string requests, AppRestoreStatus? restore)
        => File.Exists(Path.Combine(requests, "restore-app.json"))
            || restore is { State: "running", StartedAt: { } started } && DateTimeOffset.UtcNow - started < RestoreStuckAfter;

    private static async Task<AppRestoreStatus?> ReadRestoreAsync(IConfiguration configuration, CancellationToken token)
    {
        var path = Path.Combine(configuration["Installation:StatusDirectory"] ?? DefaultStatusDirectory, "restore-app.json");
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<AppRestoreStatus>(stream, JsonOptions, token);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return new("failed", null, null, null, null, "The restore status could not be read.");
        }
    }

    /// <summary>Drops restore-app.json for the root unit automaton-backup-restore.path, which validates it again and runs restore.sh --app.</summary>
    public static async Task<InstallationBackupRequestResult> RequestAppRestoreAsync(
        IConfiguration configuration, string backup, string app, CancellationToken token)
    {
        var requests = RequestsDirectory(configuration);
        if (!Directory.Exists(requests)) return InstallationBackupRequestResult.TriggerMissing;
        var target = Path.Combine(requests, "restore-app.json");
        if (Directory.Exists(target)) return InstallationBackupRequestResult.TriggerBlocked;
        if (File.Exists(target)) return InstallationBackupRequestResult.InProgress;
        var temporary = Path.Combine(requests, $".restore-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new { backup, app }), token);
            File.Move(temporary, target);
            return InstallationBackupRequestResult.Accepted;
        }
        catch (IOException) when (File.Exists(target)) { return InstallationBackupRequestResult.InProgress; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return InstallationBackupRequestResult.TriggerBlocked;
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    public const int MinimumKeep = 3;
    public const int MaximumKeep = 365;

    public static bool IsValidSettings(int keep, string? time)
        => keep is >= MinimumKeep and <= MaximumKeep && time is not null && TimePattern().IsMatch(time);

    /// <summary>Drops settings.json for the root unit automaton-backup-settings.path, which validates it again and applies it.</summary>
    public static async Task<InstallationBackupRequestResult> RequestSettingsAsync(
        IConfiguration configuration, BackupSettingsRequest settings, CancellationToken token)
    {
        var requests = RequestsDirectory(configuration);
        if (!Directory.Exists(requests)) return InstallationBackupRequestResult.TriggerMissing;
        var target = Path.Combine(requests, "settings.json");
        if (Directory.Exists(target)) return InstallationBackupRequestResult.TriggerBlocked;
        if (File.Exists(target)) return InstallationBackupRequestResult.InProgress;
        var temporary = Path.Combine(requests, $".settings-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new { keep = settings.Keep, time = settings.Time }), token);
            File.Move(temporary, target);
            return InstallationBackupRequestResult.Accepted;
        }
        catch (IOException) when (File.Exists(target)) { return InstallationBackupRequestResult.InProgress; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return InstallationBackupRequestResult.TriggerBlocked;
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string RequestsDirectory(IConfiguration configuration)
        => configuration["Installation:BackupRequestsDirectory"] ?? DefaultRequestsDirectory;

    private static async Task<InstallationBackupStatus> ReadStatusFileAsync(IConfiguration configuration, CancellationToken token)
    {
        var path = Path.Combine(configuration["Installation:StatusDirectory"] ?? DefaultStatusDirectory, "backup.json");
        var backupNow = $"sudo bash {InstallDirectory}/backup.sh";
        if (!File.Exists(path))
            return new(false, null, null, null, 0, null, backupNow, null, null, []);
        try
        {
            await using var stream = File.OpenRead(path);
            var file = await JsonSerializer.DeserializeAsync<StatusFile>(stream, JsonOptions, token)
                ?? throw new JsonException("Empty backup status.");
            var backups = (file.Backups ?? [])
                .Where(backup => backup.Name is not null && NamePattern().IsMatch(backup.Name))
                .Select(backup => new InstallationBackup(backup.Name!, backup.CreatedAt, backup.SizeBytes,
                    $"sudo bash {InstallDirectory}/restore.sh {backup.Name}", backup.ArchiveSizeBytes, backup.ArchiveSha256,
                    (backup.Apps ?? []).Where(app => app.Id is not null && AppIdPattern().IsMatch(app.Id))
                        .Select(app => new InstallationBackupApp(app.Id!, app.Kind ?? "web", app.SizeBytes)).ToList(),
                    CleanWarnings(backup.Warnings)))
                .ToList();
            return new(true, file.LastAttemptAt, file.LastSuccessAt, file.LastError, file.Keep, file.Directory, backupNow, file.BackupRecipient, file.BackupKeyCommand, backups, file.NextRunAt, NightlyTime: file.NightlyTime, BackupKeyRemoveCommand: file.BackupKeyRemoveCommand) { Warnings = CleanWarnings(file.Warnings), RemoteApps = CleanRemoteApps(file.RemoteApps) };
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(true, null, null, "The backup status file could not be read.", 0, null, backupNow, null, null, []);
        }
    }

    private static List<string> CleanWarnings(List<string>? warnings)
        => (warnings ?? []).Where(warning => !string.IsNullOrWhiteSpace(warning)).ToList();

    private static List<RemoteBackupApp> CleanRemoteApps(List<StatusRemoteApp>? apps)
        => (apps ?? []).Where(app => Guid.TryParse(app.Id, out _) && !string.IsNullOrWhiteSpace(app.Name))
            .Select(app => new RemoteBackupApp(app.Id!, app.Name!, app.Runner ?? string.Empty)).ToList();

    public static string? GetArchivePath(IConfiguration configuration, InstallationBackupStatus status, string name)
    {
        if (!NamePattern().IsMatch(name) || !status.Backups.Any(backup => backup.Name == name)) return null;
        var path = Path.Combine(configuration["Installation:BackupDirectory"] ?? DefaultBackupDirectory, name + ".tar.age");
        var file = new FileInfo(path);
        return file.Exists && file.LinkTarget is null ? path : null;
    }

    public static InstallationCheck ToCheck(InstallationBackupStatus status, DateTimeOffset now)
    {
        if (!status.Available)
            return new("Backups", "unverified",
                "No backup status found. Run the latest server update to enable nightly backups, and turn on your provider's server backups.");
        if (status.LastSuccessAt is not { } last)
            return new("Backups", "error", status.LastError ?? "No backup has completed yet.");
        var detail = $"Last nightly backup {last:u}; {status.Backups.Count} kept on the server. Also turn on your provider's server backups and copy backups off-host.";
        if (status.LastError is not null) return new("Backups", "error", $"{status.LastError} {detail}");
        return now - last > StaleAfter
            ? new("Backups", "error", $"The last backup is older than {StaleAfter.TotalHours:0} hours. {detail}")
            : new("Backups", "configured", detail);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex(@"^([01][0-9]|2[0-3]):[0-5][0-9]$")]
    private static partial Regex TimePattern();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    private static partial Regex AppIdPattern();

    [GeneratedRegex(@"^automaton-[0-9]{8}T[0-9]{6}Z$")]
    private static partial Regex NamePattern();

    private sealed class StatusFile
    {
        public DateTimeOffset? LastAttemptAt { get; init; }
        public DateTimeOffset? LastSuccessAt { get; init; }
        public DateTimeOffset? NextRunAt { get; init; }
        public string? LastError { get; init; }
        public string? NightlyTime { get; init; }
        public int Keep { get; init; }
        public string? Directory { get; init; }
        public string? BackupRecipient { get; init; }
        public string? BackupKeyCommand { get; init; }
        public string? BackupKeyRemoveCommand { get; init; }
        public List<string>? Warnings { get; init; }
        public List<StatusRemoteApp>? RemoteApps { get; init; }
        public List<StatusBackup>? Backups { get; init; }
    }

    private sealed class StatusBackup
    {
        public string? Name { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public long SizeBytes { get; init; }
        public long? ArchiveSizeBytes { get; init; }
        public string? ArchiveSha256 { get; init; }
        public List<string>? Warnings { get; init; }
        public List<StatusApp>? Apps { get; init; }
    }

    private sealed class StatusRemoteApp
    {
        public string? Id { get; init; }
        public string? Name { get; init; }
        public string? Runner { get; init; }
    }

    private sealed class StatusApp
    {
        public string? Id { get; init; }
        public string? Kind { get; init; }
        public long SizeBytes { get; init; }
    }
}
