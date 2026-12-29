namespace Automaton.Api.Services;

/// <summary>Empties stored <c>host-exec</c> requests that were left behind: at the start those of an earlier run, then hourly those older than a day, so no script or input stays in the database.</summary>
public sealed class HostExecSweepService(IServiceScopeFactory scopeFactory, ILogger<HostExecSweepService> logger) : BackgroundService
{
    private static readonly DateTime ProcessStart = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await SweepAsync(ProcessStart, stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await SweepAsync(DateTime.UtcNow.AddDays(-1), stoppingToken); }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Old host-exec requests could not be emptied; trying again in an hour");
            }
        }
    }

    private async Task SweepAsync(DateTime createdBefore, CancellationToken token)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var swept = await scope.ServiceProvider.GetRequiredService<RunnerExecutionOperationService>().SweepHostExecAsync(token, createdBefore);
        if (swept > 0) logger.LogInformation("Emptied {Count} host-exec request(s) that were left behind", swept);
    }
}
