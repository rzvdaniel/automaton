using Automaton.Api.Data;
using Automaton.Api.Services;
using Automaton.Core.Enums;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.ServerBackup;

public static class BackupOutcomes
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

/// <summary>
/// Starts each online Runner's backup with the storage and that Runner's repository password, records what comes back, and
/// sends the server's own encrypted archive to the same storage, keeping the newest <c>Keep</c> of them.
/// </summary>
public sealed class ServerBackupRunner(ApplicationDbContext db, BackupStorageSettings settings, IRunnerActionCommands runner,
    IBackupObjectStore store, IConfiguration configuration, ILogger<ServerBackupRunner> logger, ActiveApiService? activeApi = null)
{
        private static readonly TimeSpan RunLimit = TimeSpan.FromHours(2), AskLimit = TimeSpan.FromSeconds(30);
    internal static readonly SemaphoreSlim OneAtATime = new(1, 1);

    internal static async Task<string?> StartOneAsync(ActiveApiService? api, CancellationToken token)
    {
        if (!await OneAtATime.WaitAsync(0, token)) return "A backup or restore is already running.";
        if (api is not { MayStartLongWork: false }) return null;
        OneAtATime.Release();
        return "The server is starting or being updated. Try again in a few minutes.";
    }

    /// <summary>Returns false when a run is already going.</summary>
    public async Task<bool> RunAsync(DateTime now, CancellationToken token)
    {
        if (await StartOneAsync(activeApi, token) is not null) return false;
        try
        {
            var storage = await settings.GetAccessAsync(token);
            var refusal = storage is { } known ? await RefusalAsync(known.Access, token) : null;
            foreach (var machine in await OnlineMachinesAsync(now, token))
                await BackupMachineAsync(machine.Id, machine.Name, storage, refusal, token);
            if (storage is { } configured)
                await SendServerArchiveAsync(configured.Access, configured.Keep, await settings.ServerFolderAsync(token) + "/", token);
            return true;
        }
        finally { OneAtATime.Release(); }
    }

    /// <summary>restic keeps trying a refused key for about 15 minutes per app, so the server asks the storage once first.</summary>
    private async Task<string?> RefusalAsync(BackupStorageAccess storage, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(AskLimit);
        try
        {
            await store.ListAsync(storage, await settings.ServerFolderAsync(token) + "/", limit.Token);
            return null;
        }
        catch (BackupStorageRefusedException exception) { return exception.Message; }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested) { return null; }
    }

    private async Task<List<(Guid Id, string Name)>> OnlineMachinesAsync(DateTime now, CancellationToken token)
        => (await settings.BackedUpMachines()
            .Select(item => new { item.Id, item.Name, item.ConnectionId, item.LastHeartbeatAtUtc })
            .ToListAsync(token))
            .Where(item => RunnerPresenceEvaluator.IsOnline(item.ConnectionId, item.LastHeartbeatAtUtc, now))
            .Select(item => (item.Id, item.Name)).ToList();

    private sealed record StorageForRunner((BackupStorageAccess Access, int Keep)? Allowed, BackupStorageAccess? Sent, string? Refusal, string Where);

    private async Task<StorageForRunner> StorageForAsync(Guid id, (BackupStorageAccess Access, int Keep)? storage, string? refusal, CancellationToken token)
    {
        if (storage is not { } configured) return new(null, null, null, "this machine only");
        if (!await settings.MayReceiveStorageAsync(id, token))
            return new(null, null, null, "this machine only; the storage access is sent only to Runners a system administrator owns or allowed");
        return refusal is null ? new(storage, configured.Access, null, "this machine and the storage") : new(storage, null, refusal, "this machine only");
    }

    private async Task BackupMachineAsync(Guid id, string name, (BackupStorageAccess Access, int Keep)? initialStorage, string? refusal, CancellationToken token)
    {
        var started = DateTime.UtcNow;
        var password = await settings.PasswordForAsync(id, token);
        var (storage, sent, refused, where) = await StorageForAsync(id, initialStorage, refusal, token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(RunLimit);
        RunnerBackupResult result;
        try
        {
            var done = await runner.SendScrubbedAsync<HostBackupResult>(id, "host-backup",
                new HostBackupRequest(id, password, sent, storage?.Keep ?? BackupStorageSettings.DefaultKeep), limit.Token);
            var errors = done.Errors.Select(error => Scrub(error, storage, password)).ToList();
            if (refused is not null) errors.Insert(0, $"The apps were copied on this machine only, not off-site. {refused} Check the storage key on the Storage tab.");
            result = new(id, name, started, DateTime.UtcNow, errors.Count == 0 ? BackupOutcomes.Succeeded : BackupOutcomes.Failed,
                where, done.Apps, done.BytesAdded, done.Seconds, errors,
                ReachedStorage(errors, storage));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
        {
            if (initialStorage is null && exception.Message.Contains("Unknown App Action command", StringComparison.OrdinalIgnoreCase)) return; // an older Runner without host-backup
            var message = exception is OperationCanceledException ? "The Runner did not finish the backup in time." : exception.Message;
            logger.LogWarning("The backup of {Runner} failed: {Reason}", name, Scrub(message, storage, password));
            result = new(id, name, started, DateTime.UtcNow, BackupOutcomes.Failed, where, 0, 0, 0, [Scrub(message, storage, password)]);
        }
        await settings.SaveResultAsync(result, CancellationToken.None);
    }

    private static string? ReachedStorage(List<string> errors, (BackupStorageAccess Access, int Keep)? sent)
        => errors.Count == 0 && sent is { } storage ? BackupStorageSettings.DestinationOf(storage.Access) : null;

    private async Task SendServerArchiveAsync(BackupStorageAccess storage, int keep, string prefix, CancellationToken token)
    {
        string? archive = null;
        ServerArchiveResult result;
        try
        {
            var status = await InstallationBackups.ReadAsync(configuration, token);
            var latest = status.Backups.OrderByDescending(backup => backup.CreatedAt).FirstOrDefault();
            var path = latest is null ? null : InstallationBackups.GetArchivePath(configuration, status, latest.Name);
            if (latest is null || path is null)
                result = new(DateTime.UtcNow, BackupOutcomes.Skipped, null, "The server has no encrypted backup to send yet.");
            else
            {
                archive = latest.Name;
                await store.PutFileAsync(storage, prefix + latest.Name + ".tar.age", path, token);
                await PruneAsync(storage, keep, prefix, token);
                result = new(DateTime.UtcNow, BackupOutcomes.Succeeded, archive, null, BackupStorageSettings.DestinationOf(storage));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
        {
            result = new(DateTime.UtcNow, BackupOutcomes.Failed, archive, Scrub(exception.Message, (storage, keep), ""));
        }
        await settings.SaveServerResultAsync(result, CancellationToken.None);
    }

    private async Task PruneAsync(BackupStorageAccess storage, int keep, string prefix, CancellationToken token)
    {
        var keys = (await store.ListAsync(storage, prefix, token)).Where(key => key.EndsWith(".tar.age", StringComparison.Ordinal))
            .OrderByDescending(key => key, StringComparer.Ordinal).ToList();
        foreach (var old in keys.Skip(keep)) await store.DeleteAsync(storage, old, token);
    }

    internal static string Scrub(string text, (BackupStorageAccess Access, int Keep)? storage, string password)
    {
        foreach (var secret in new[] { storage?.Access.SecretKey, storage?.Access.AccessKey, password })
            if (!string.IsNullOrEmpty(secret)) text = text.Replace(secret, "***", StringComparison.Ordinal);
        return text.Length <= 1900 ? text : text[..1900];
    }
}
