using System.Text.Json;

namespace Automaton.Api.Services;

public sealed record RestoreCheckResult(string State, DateTimeOffset? CheckedAt, string? Message, string? Backup,
    IReadOnlyList<string> Checks, int? Tables, int? Apps, int? RestoreSeconds, bool EncryptedFileTested);

public sealed record RestoreCheckStatus(bool Enabled, string Schedule, DateTimeOffset? NextRunAt, RestoreCheckResult? Latest,
    IReadOnlyList<RestoreCheckResult> History, bool TriggerAvailable, bool RequestPending)
{
    public bool NeverRan => Latest is null && History.Count == 0;
    public bool Failed => Latest?.State == "failed";
}

public readonly record struct RestoreCheckSettingsRequest(bool Enabled, string Schedule);

/// <summary>Reads the restore check that the host's restore-check.sh records in backup.json, and drops request files the host applies.</summary>
public static class RestoreCheck
{
    public const int HistoryLimit = 90;
    public const string DefaultSchedule = "weekly";
    public static readonly IReadOnlyList<string> Schedules = ["daily", "weekly", "monthly"];
    private const string RunRequestFile = "restore-check.json";
    private const string SettingsRequestFile = "restore-check-settings.json";

    public static bool IsValidSchedule(string? schedule) => schedule is not null && Schedules.Contains(schedule);

    public static async Task<RestoreCheckStatus> ReadAsync(IConfiguration configuration, CancellationToken token)
    {
        var requests = RequestsDirectory(configuration);
        var settings = await ReadSettingsRequestAsync(requests, token);
        var file = await ReadFileAsync(configuration, token);
        var latest = file is null ? null : ToResult(file);
        var history = (file?.History ?? []).Select(ToResult).Take(HistoryLimit).ToList();
        var schedule = settings?.Schedule ?? (IsValidSchedule(file?.Schedule) ? file!.Schedule! : DefaultSchedule);
        var enabled = IsEnabled(settings, file, latest);
        return new(enabled, schedule, file?.NextRunAt, latest is { State: "off" or "pending" } ? null : latest, history,
            Directory.Exists(requests), File.Exists(Path.Combine(requests, RunRequestFile)));
    }

    private static bool IsEnabled(RestoreCheckSettingsRequest? settings, StatusFile? file, RestoreCheckResult? latest)
        => settings?.Enabled ?? file?.Enabled ?? latest?.State != "off";

    private static async Task<StatusFile?> ReadFileAsync(IConfiguration configuration, CancellationToken token)
    {
        var path = Path.Combine(configuration["Installation:StatusDirectory"] ?? InstallationBackups.DefaultStatusDirectory, "backup.json");
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            return (await JsonSerializer.DeserializeAsync<BackupFile>(stream, JsonOptions, token))?.RestoreCheck;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    public static Task<InstallationBackupRequestResult> RequestRunAsync(IConfiguration configuration, string requestedBy, DateTimeOffset now, CancellationToken token)
        => DropAsync(configuration, RunRequestFile, new { requestedBy = InstallationUpdate.SafeLabel(requestedBy), requestedAtUtc = now }, token);

    public static Task<InstallationBackupRequestResult> RequestSettingsAsync(IConfiguration configuration, RestoreCheckSettingsRequest settings, CancellationToken token)
        => DropAsync(configuration, SettingsRequestFile, new { check = settings.Enabled ? "on" : "off", schedule = settings.Schedule }, token);

    private static async Task<InstallationBackupRequestResult> DropAsync(IConfiguration configuration, string name, object content, CancellationToken token)
    {
        var requests = RequestsDirectory(configuration);
        if (!Directory.Exists(requests)) return InstallationBackupRequestResult.TriggerMissing;
        var target = Path.Combine(requests, name);
        if (Directory.Exists(target)) return InstallationBackupRequestResult.TriggerBlocked;
        if (File.Exists(target)) return InstallationBackupRequestResult.InProgress;
        var temporary = Path.Combine(requests, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(content), token);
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

    private static async Task<RestoreCheckSettingsRequest?> ReadSettingsRequestAsync(string requests, CancellationToken token)
    {
        var path = Path.Combine(requests, SettingsRequestFile);
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            var request = await JsonSerializer.DeserializeAsync<SettingsFile>(stream, JsonOptions, token);
            return request is null || !IsValidSchedule(request.Schedule) ? null : new(request.Check != "off", request.Schedule!);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static RestoreCheckResult ToResult(StatusFile file)
        => new(file.State ?? "unknown", file.CheckedAt, file.Message, file.Backup, file.Checks ?? [], file.Tables, file.Apps, file.RestoreSeconds, file.EncryptedFileTested);

    private static string RequestsDirectory(IConfiguration configuration)
        => configuration["Installation:BackupRequestsDirectory"] ?? InstallationBackups.DefaultRequestsDirectory;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed class BackupFile { public StatusFile? RestoreCheck { get; init; } }

    private sealed class SettingsFile
    {
        public string? Check { get; init; }
        public string? Schedule { get; init; }
    }

    private sealed class StatusFile
    {
        public bool? Enabled { get; init; }
        public string? State { get; init; }
        public DateTimeOffset? CheckedAt { get; init; }
        public string? Message { get; init; }
        public string? Backup { get; init; }
        public List<string>? Checks { get; init; }
        public int? Tables { get; init; }
        public int? Apps { get; init; }
        public int? RestoreSeconds { get; init; }
        public bool EncryptedFileTested { get; init; }
        public string? Schedule { get; init; }
        public DateTimeOffset? NextRunAt { get; init; }
        public List<StatusFile>? History { get; init; }
    }
}
