using Automaton.Api.Data;
using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.ServerBackup;

public enum AppRestoreSource { Local, Storage }

public sealed record ReplacementAppRestore(Guid AppId, bool Restored, string? Error);

public sealed record AppRestoreOutcome(bool Accepted, string? Error, HostRestoreResult? Result);

/// <summary>Asks the Runner that runs an app to restore that app's data from its own local backups or from the off-site repository, with the repository passwords the server keeps.</summary>
public sealed class AppRestoreRunner(ApplicationDbContext db, BackupStorageSettings settings, IRunnerActionCommands runner, IServiceScopeFactory scopes, ILogger<AppRestoreRunner> logger, TimeSpan? presenceCheckInterval = null, ActiveApiService? activeApi = null)
{
    private readonly TimeSpan presenceInterval = presenceCheckInterval ?? TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RunLimit = TimeSpan.FromHours(2);

    public async Task<AppRestoreOutcome> RestoreAsync(Guid appId, Guid? runnerId, AppRestoreSource source, Guid? fromRunnerId, CancellationToken token)
    {
        var target = runnerId ?? await db.AppDeploymentTargets.AsNoTracking()
            .Where(item => item.WebAppId == appId && item.ExecutionRunnerId != null)
            .OrderByDescending(item => item.IsDefault).Select(item => item.ExecutionRunnerId).FirstOrDefaultAsync(token);
        if (target is not { } id) return new(false, "That app does not run on a Runner.", null);
        if (!await db.AppDeploymentTargets.AnyAsync(item => item.WebAppId == appId && item.ExecutionRunnerId == id, token))
            return new(false, "That app does not run on that Runner.", null);
        var (storage, refusal) = await StorageForAsync(id, source, token);
        if (refusal is not null) return new(false, refusal, null);
        var runnerName = await RunnerNameIfOfflineAsync(db, id, token);
        if (runnerName is not null) return new(false, OfflineMessage(runnerName), null);
        if (await ServerBackupRunner.StartOneAsync(activeApi, token) is { } busy) return new(false, busy, null);
        var password = "";
        Task<string?>? watcher = null;
        var sourcePassword = "";
        try
        {
            var from = fromRunnerId ?? id;
            password = await settings.PasswordForAsync(id, token);
            sourcePassword = await settings.PasswordForAsync(from, token);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(RunLimit);
            using var watch = new CancellationTokenSource();
            watcher = WatchRunnerAsync(id, limit, watch.Token);
            var request = new HostRestoreRequest(id, appId, password, storage, from, sourcePassword);
            try { return new(true, null, await runner.SendScrubbedAsync<HostRestoreResult>(id, "host-restore", request, limit.Token)); }
            finally { await watch.CancelAsync(); }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning("Restoring app {App} on Runner {Runner} failed", appId, id);
            if (exception is OperationCanceledException && await OfflineNameAsync(watcher) is { } name) return new(false, OfflineMessage(name), null);
            return new(false, exception is OperationCanceledException ? "The Runner did not finish the restore in time." : Scrub(exception.Message, storage, password, sourcePassword), null);
        }
        finally { ServerBackupRunner.OneAtATime.Release(); }
    }

    private async Task<(BackupStorageAccess? Storage, string? Refusal)> StorageForAsync(Guid id, AppRestoreSource source, CancellationToken token)
    {
        if (source != AppRestoreSource.Storage) return (null, null);
        var storage = (await settings.GetAccessAsync(token))?.Access;
        if (storage is null) return (null, "No backup storage is set.");
        if (!await settings.MayReceiveStorageAsync(id, token)) return (null, "The storage access is sent only to Runners a system administrator owns or allowed.");
        return (storage, null);
    }

    // The cancelled request can end before the watcher has returned the Runner's name.
    private static async Task<string?> OfflineNameAsync(Task<string?>? watcher)
    {
        if (watcher is null) return null;
        await Task.WhenAny(watcher);
        return watcher.IsCompletedSuccessfully ? await watcher : null;
    }

    private static string OfflineMessage(string runnerName)
        => $"That app's Runner ({runnerName}) is offline. Start it, or restore the app to another Runner.";

    private async Task<string?> RunnerNameIfOfflineAsync(ApplicationDbContext context, Guid runnerId, CancellationToken token)
    {
        var found = await context.Runners.AsNoTracking().Where(item => item.Id == runnerId)
            .Select(item => new { item.Name, item.ConnectionId, item.LastHeartbeatAtUtc }).FirstOrDefaultAsync(token);
        return found is null || !RunnerPresenceEvaluator.IsOnline(found.ConnectionId, found.LastHeartbeatAtUtc, DateTime.UtcNow) ? found?.Name ?? runnerId.ToString() : null;
    }

    private async Task<string?> WatchRunnerAsync(Guid runnerId, CancellationTokenSource limit, CancellationToken done)
    {
        try
        {
            while (true)
            {
                await Task.Delay(presenceInterval, done);
                var name = await CheckedNameAsync(runnerId, done);
                if (name is null) continue;
                await limit.CancelAsync();
                return name;
            }
        }
        catch (OperationCanceledException) { return null; }
    }

    private async Task<string?> CheckedNameAsync(Guid runnerId, CancellationToken done)
    {
        try
        {
            // The request's own context is busy with the Runner call, so the check uses a context of its own.
            using var scope = scopes.CreateScope();
            return await RunnerNameIfOfflineAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), runnerId, done);
        }
        catch (Exception exception) when (!done.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not check whether Runner {Runner} is online during a restore; trying again", runnerId);
            return null;
        }
    }

    public async Task<IReadOnlyList<ReplacementAppRestore>> RestoreReplacementAsync(Guid runnerId, Guid fromRunnerId, CancellationToken token)
    {
        var appIds = await db.AppDeploymentTargets.AsNoTracking().Where(item => item.ExecutionRunnerId == runnerId)
            .Select(item => item.WebAppId).Distinct().ToListAsync(token);
        var results = new List<ReplacementAppRestore>();
        foreach (var appId in appIds)
        {
            var outcome = await RestoreAsync(appId, runnerId, AppRestoreSource.Storage, fromRunnerId, token);
            results.Add(new(appId, outcome.Accepted, outcome.Error));
        }
        return results;
    }

    private static string Scrub(string message, BackupStorageAccess? storage, params string[] passwords)
    {
        var text = ServerBackupRunner.Scrub(message, storage is null ? null : (storage, 0), "");
        foreach (var password in passwords.Where(item => item.Length > 0)) text = text.Replace(password, "***");
        return text;
    }
}
