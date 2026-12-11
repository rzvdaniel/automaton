using Automaton.Api.Services;
using Automaton.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.ServerBackup;

/// <summary>Asks each online Runner to prove its backups restore (repository check plus one app restored into a throwaway folder) and records the result per Runner.</summary>
public sealed class RestoreDrillRunner(BackupStorageSettings settings, IRunnerActionCommands runner, ILogger<RestoreDrillRunner> logger)
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(7);
    private static readonly TimeSpan RunLimit = TimeSpan.FromHours(1);

    /// <summary>Drills every online machine whose last drill is older than <paramref name="olderThan"/>; returns false when a backup or drill is already running.</summary>
    public async Task<bool> RunAsync(DateTime now, TimeSpan olderThan, CancellationToken token)
    {
        if (!await ServerBackupRunner.OneAtATime.WaitAsync(0, token)) return false;
        try
        {
            var last = (await settings.GetDrillsAsync(token)).ToDictionary(item => item.RunnerId, item => item.FinishedAtUtc);
            var machines = await settings.BackedUpMachines()
                .Select(item => new { item.Id, item.Name, item.ConnectionId, item.LastHeartbeatAtUtc }).ToListAsync(token);
            foreach (var machine in machines.Where(item => RunnerPresenceEvaluator.IsOnline(item.ConnectionId, item.LastHeartbeatAtUtc, now)
                && (!last.TryGetValue(item.Id, out var finished) || now - finished >= olderThan)))
                await DrillMachineAsync(machine.Id, machine.Name, token);
            return true;
        }
        finally { ServerBackupRunner.OneAtATime.Release(); }
    }

    private async Task DrillMachineAsync(Guid id, string name, CancellationToken token)
    {
        var password = await settings.PasswordForAsync(id, token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(RunLimit);
        RestoreDrillResult result;
        try
        {
            var done = await runner.SendScrubbedAsync<HostDrillResult>(id, "host-restore-drill", new HostDrillRequest(id, password), limit.Token);
            result = new(id, name, DateTime.UtcNow, BackupOutcomes.Succeeded, done.AppsInRepository, 1, done.FilesRestored, done.Seconds, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
        {
            if (exception.Message.Contains("Unknown App Action command", StringComparison.OrdinalIgnoreCase)) return;
            var message = exception is OperationCanceledException ? "The Runner did not finish the restore test in time." : exception.Message;
            logger.LogWarning("The restore drill of {Runner} failed", name);
            result = new(id, name, DateTime.UtcNow, BackupOutcomes.Failed, 0, 0, 0, 0, ServerBackupRunner.Scrub(message, null, password));
        }
        await settings.SaveDrillAsync(result, CancellationToken.None);
    }
}
