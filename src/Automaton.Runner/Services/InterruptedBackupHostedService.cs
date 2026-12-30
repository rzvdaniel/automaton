using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Automaton.Runner.Console.Services;

/// <summary>Resumes the apps that a backup or restore left paused or stopped when the last Runner ended. Starts before the apps do.</summary>
internal sealed class InterruptedBackupHostedService(HostBackupService backups, RunnerRuntimeContainerManager runtime,
    ILogger<InterruptedBackupHostedService> logger) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private Task restores = Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        runtime.StartHold = backups.StartHold;
        try { restores = await backups.RecoverAsync(cancellationToken, stopping.Token); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not look for apps left paused by an interrupted backup.");
        }
        backups.HoldEnded += RetryNow;
    }

    private async void RetryNow()
    {
        try { await runtime.RetryPendingReconciliationAsync(stopping.Token); }
        catch (Exception exception) { logger.LogDebug(exception, "The apps could not be checked right after a restore."); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        backups.HoldEnded -= RetryNow;
        await stopping.CancelAsync();
        await restores;
    }

    public void Dispose() => stopping.Dispose();
}
