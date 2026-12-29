using Automaton.Api.Services;

namespace Automaton.Api.ServerBackup;

/// <summary>
/// Starts the Runner backups whenever the host's own backup (the nightly one or Back up now) has finished a new attempt,
/// so the nightly time stays the one setting that exists.
/// </summary>
public sealed class ServerBackupWatcher(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<ServerBackupWatcher> logger, ActiveApiService activeApi) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await CheckAsync(stoppingToken); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "The Runner backup check failed; it will be tried again.");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task CheckAsync(CancellationToken token)
    {
        if (!activeApi.MayStartLongWork) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<RestoreDrillRunner>().RunAsync(DateTime.UtcNow, RestoreDrillRunner.Interval, token);
        var status = await InstallationBackups.ReadAsync(configuration, token);
        if (status.LastAttemptAt is not { } attempt) return;
        var settings = scope.ServiceProvider.GetRequiredService<BackupStorageSettings>();
        var stamp = attempt.ToString("O");
        if (await settings.GetLastSeenAttemptAsync(token) == stamp) return;
        await settings.SetLastSeenAttemptAsync(stamp, token);
        await scope.ServiceProvider.GetRequiredService<ServerBackupRunner>().RunAsync(DateTime.UtcNow, token);
    }
}
