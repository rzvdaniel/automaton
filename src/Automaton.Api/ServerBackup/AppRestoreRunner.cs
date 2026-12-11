using Automaton.Api.Data;
using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.ServerBackup;

public enum AppRestoreSource { Local, Storage }

public sealed record AppRestoreOutcome(bool Accepted, string? Error, HostRestoreResult? Result);

/// <summary>Asks the Runner that runs an app to restore that app's data from its own local backups or from the off-site repository, with the repository passwords the server keeps.</summary>
public sealed class AppRestoreRunner(ApplicationDbContext db, BackupStorageSettings settings, IRunnerActionCommands runner, ILogger<AppRestoreRunner> logger)
{
    private static readonly TimeSpan RunLimit = TimeSpan.FromHours(2);
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public async Task<AppRestoreOutcome> RestoreAsync(Guid appId, Guid? runnerId, AppRestoreSource source, Guid? fromRunnerId, CancellationToken token)
    {
        var target = runnerId ?? await db.AppDeploymentTargets.AsNoTracking()
            .Where(item => item.WebAppId == appId && item.ExecutionRunnerId != null)
            .OrderByDescending(item => item.IsDefault).Select(item => item.ExecutionRunnerId).FirstOrDefaultAsync(token);
        if (target is not { } id) return new(false, "That app does not run on a Runner.", null);
        if (!await db.AppDeploymentTargets.AnyAsync(item => item.WebAppId == appId && item.ExecutionRunnerId == id, token))
            return new(false, "That app does not run on that Runner.", null);
        BackupStorageAccess? storage = null;
        if (source == AppRestoreSource.Storage)
        {
            storage = (await settings.GetAccessAsync(token))?.Access;
            if (storage is null) return new(false, "No backup storage is set.", null);
            if (!await settings.MayReceiveStorageAsync(id, token)) return new(false, "The storage access is sent only to Runners a system administrator owns or allowed.", null);
        }
        if (!await OneAtATime.WaitAsync(0, token)) return new(false, "A restore is already running.", null);
        var password = "";
        var sourcePassword = "";
        try
        {
            var from = fromRunnerId ?? id;
            password = await settings.PasswordForAsync(id, token);
            sourcePassword = await settings.PasswordForAsync(from, token);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(RunLimit);
            var request = new HostRestoreRequest(id, appId, password, storage, from, sourcePassword);
            return new(true, null, await runner.SendScrubbedAsync<HostRestoreResult>(id, "host-restore", request, limit.Token));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning("Restoring app {App} on Runner {Runner} failed", appId, id);
            return new(false, exception is OperationCanceledException ? "The Runner did not finish the restore in time." : Scrub(exception.Message, storage, password, sourcePassword), null);
        }
        finally { OneAtATime.Release(); }
    }

    private static string Scrub(string message, BackupStorageAccess? storage, params string[] passwords)
    {
        var text = ServerBackupRunner.Scrub(message, storage is null ? null : (storage, 0), "");
        foreach (var password in passwords.Where(item => item.Length > 0)) text = text.Replace(password, "***");
        return text;
    }
}
