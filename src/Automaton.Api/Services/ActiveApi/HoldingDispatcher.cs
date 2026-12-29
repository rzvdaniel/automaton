using System.Collections.Concurrent;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;

namespace Automaton.Api.Services;

public sealed class HoldingDispatcher(IDispatcher inner, TimeProvider time, ILogger<HoldingDispatcher> logger) : IDispatcher
{
    private static readonly TimeSpan RetriedByCap = TimeSpan.FromMinutes(3);
    private readonly ConcurrentQueue<(MediumMessage Message, DateTimeOffset HeldAt)> held = new();
    private volatile Run? run;

    private sealed record Run(CancellationToken Stopping);

    private bool IsRunning => run is { Stopping.IsCancellationRequested: false };

    public async ValueTask StartAsync(CancellationToken stoppingToken)
    {
        await inner.StartAsync(stoppingToken);
        run = new Run(stoppingToken);
        await SendHeldAsync();
    }

    public async ValueTask EnqueueToPublish(MediumMessage message)
    {
        if (IsRunning)
        {
            await inner.EnqueueToPublish(message);
            return;
        }
        held.Enqueue((message, time.GetUtcNow()));
        await SendHeldAsync();
    }

    private async Task SendHeldAsync()
    {
        while (IsRunning && held.TryDequeue(out var next))
        {
            if (time.GetUtcNow() - next.HeldAt >= RetriedByCap) continue;
            try { await inner.EnqueueToPublish(next.Message); }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Message {MessageId} could not be sent; it is tried again in a few minutes", next.Message.DbId);
            }
        }
    }

    public ValueTask EnqueueToExecute(MediumMessage message, ConsumerExecutorDescriptor? descriptor = null)
        => inner.EnqueueToExecute(message, descriptor);

    public Task EnqueueToScheduler(MediumMessage message, DateTime publishTime, object? transaction = null)
        => inner.EnqueueToScheduler(message, publishTime, transaction);

    public void Dispose() => inner.Dispose();
}
