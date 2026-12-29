using Automaton.Api.Config;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Services;

/// <summary>
/// Dispatches pending deployment operations on the API instance that owns the
/// assigned Runner connection. This is deployment-operation recovery, rather
/// than a general-purpose scheduler.
/// </summary>
public class DeploymentOperationDispatcher(
    IServiceScopeFactory scopeFactory,
    ILogger<DeploymentOperationDispatcher> logger,
    IOptions<DeploymentDispatchOptions> options) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim wakeUp = new(0, 1);
    private volatile bool finishing;
    private volatile bool idle;

    internal void Notify()
    {
        try { wakeUp.Release(); }
        catch (SemaphoreFullException)
        {
            // A scan is already requested. Operations stay authoritative in the database.
        }
    }

    internal async Task FinishRunningAsync(TimeSpan limit, CancellationToken token)
    {
        idle = false;
        finishing = true;
        for (var end = DateTime.UtcNow + limit; !idle && DateTime.UtcNow < end;)
        {
            Notify();
            await Task.Delay(200, token);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        finishing = false;
        var activeOperations = new Dictionary<Guid, Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await StartAvailableOperationsAsync(activeOperations, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Deployment operation owner dispatch failed");
                }

                try { await wakeUp.WaitAsync(PollInterval, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            }
        }
        // Observe every execution and keep its scope alive until it has stopped.
        // ExecuteAsync retains unfinished leases/packages when the API wait is cancelled.
        finally { await Task.WhenAll(activeOperations.Values); }
    }

    private async Task StartAvailableOperationsAsync(Dictionary<Guid, Task> activeOperations, CancellationToken stoppingToken)
    {
        foreach (var id in activeOperations.Where(item => item.Value.IsCompleted).Select(item => item.Key).ToList())
            activeOperations.Remove(id);
        if (finishing)
        {
            idle = activeOperations.Count == 0;
            return;
        }
        var available = options.Value.MaximumConcurrentOperations - activeOperations.Count;

        foreach (var id in await FindOperationsAsync(available, activeOperations.Keys, stoppingToken))
            activeOperations.Add(id, ExecuteOperationAsync(id, stoppingToken));
    }

    protected virtual async Task<IReadOnlyList<Guid>> FindOperationsAsync(int available, IReadOnlyCollection<Guid> running, CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<DeploymentOperationService>();
        await service.FailTimedOutOperationsAsync(stoppingToken);
        return available <= 0 ? [] : await service.GetDispatchableOwnedOperationIdsAsync(available, running, stoppingToken);
    }

    protected virtual async Task RunOperationAsync(Guid operationId, CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DeploymentOperationService>().ExecuteAsync(operationId, stoppingToken);
    }

    private async Task ExecuteOperationAsync(Guid operationId, CancellationToken stoppingToken)
    {
        try
        {
            await RunOperationAsync(operationId, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The operation service retains unfinished durable state during API shutdown.
        }
        catch (DeploymentOperationLeaseActiveException)
        {
            // Another API instance owns a live attempt; the database claim remains authoritative.
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Deployment operation {OperationId} dispatch failed", operationId);
        }
        finally { if (!stoppingToken.IsCancellationRequested) Notify(); }
    }

    public override void Dispose()
    {
        base.Dispose();
        wakeUp.Dispose();
        GC.SuppressFinalize(this);
    }
}
